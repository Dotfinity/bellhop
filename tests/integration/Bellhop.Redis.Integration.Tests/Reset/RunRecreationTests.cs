using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The recreate-run script's mode 'run', through the store's lease renewal and progress write of a run whose job's
/// record a reset erased, against a real server: the record comes back as Processing in every structure a Processing job
/// is in, with its lease; it does not while the marker is present and unflagged, once the lease has passed by the server's
/// clock, or for a run the store does not remember; and a job that took the run's unique key during the pause is
/// cancelled with reason DuplicateAfterReset in the same script when it never ran, while one that is Processing or Failed
/// refuses the re-creation, so no two active jobs hold the key.
/// Every write is checked against the script rules, the key layout and the running counters after each test.
/// </summary>
public sealed class RunRecreationTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";
    private const string _queue = "mail";
    private const string _unique = "invoice-7";
    private const string _recurring = "nightly-cleanup";
    private const long _earlier = 60_000_000;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private static readonly string[] _writeKinds = ["renew", "progress"];

    private static readonly string[] _holderStates = ["Scheduled", "Enqueued", "Awaiting", "Unroutable", "Cancelled", "gone", "none", "Processing", "Failed"];

    private readonly CapturingLoggerProvider _logs = new();
    private ILoggerFactory? _factory;

    public static TheoryData<string> Writes => new(_writeKinds);

    /// <summary>
    /// What the store finds of the marker after the run's record was erased, and whether the write re-creates the record:
    /// only while the marker is missing or flagged, as the reconciliation lasts.
    /// </summary>
    public static TheoryData<string, string, bool> Markers => new(
        new (string Marker, bool Recreates)[]
        {
            ("missing", true),
            ("flagged", true),
            ("older, flagged", true),
            ("older, unflagged", false),
            ("a later last reset, unflagged", false),
            ("learned by the node, unflagged", false),
            ("unchanged, the record deleted by an operator", false),
        }.SelectMany(c => _writeKinds.Select(w => (w, c.Marker, c.Recreates))));

    /// <summary>The state of the job that holds the run's unique key when the run's record is re-created.</summary>
    public static TheoryData<string, string> Holders => new(_holderStates.SelectMany(h => _writeKinds.Select(w => (w, h))));

    private ILoggerFactory Factory => _factory ??= LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    [Theory]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "TECH-130")]
    [Trait("Req", "SCN-504")]
    [MemberData(nameof(Writes))]
    public async Task AWriteThatFindsItsRecordErasedByAFlush_RecreatesItAsProcessing_InEveryStructureAProcessingJobIsIn(string write)
    {
        var store = Worker();
        var occurrence = new NewOccurrence(
            _recurring,
            new NewJob("PlainJob", "{}", _queue, concurrencyKey: "tenant-42", isLongRunning: true, tags: ["billing"], correlationId: "order-9"),
            OverlapPolicy.Skip);
        var job = (await store.CreateOccurrenceAsync(occurrence, _node, Ct)).Job!.Id;

        // The size an earlier attempt's captured log leaves on the job.
        await Server.AdminDatabase.HashSetAsync(store.Keys.Job(job), "log-size", "120");
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        var claim = await HashAsync(store.Keys.Job(job));
        claim.Should().ContainKey("log-size");
        var entries = await EntriesAsync(store, job.Value);
        entries.Should().HaveCount(5, "the job is filed under all jobs, its queue, its name, its tag and its correlation id");
        await Scope.FlushAsync();

        (bool Written, DateTimeOffset? Deadline) result = default;
        var lines = await CallRecording.RecordAsync(Scope, async () => result = await WriteAsync(write, store, job, token));

        result.Written.Should().BeTrue();
        var callTime = CallRecording.Time(LastCall(lines, "recreate-run"));
        var deadline = write == "renew" ? callTime + RedisText.Microseconds(_lease) : long.Parse(claim["lease-expires"], CultureInfo.InvariantCulture);
        if (write == "renew")
        {
            result.Deadline.Should().Be(RedisText.Time(deadline), "the renewal answers the re-created lease");
        }

        var recreated = await HashAsync(store.Keys.Job(job));
        recreated.Where(f => !f.Key.StartsWith("progress", StringComparison.Ordinal)).Should().BeEquivalentTo(
            Expected(claim, callTime, deadline), "the claim's fields come back, Processing under the run's lease");
        var database = Server.AdminDatabase;
        var id = job.Value;
        var seq = double.Parse(claim["seq"], CultureInfo.InvariantCulture);
        (await database.SortedSetScoreAsync(store.Keys.Leases, id)).Should().Be(deadline);
        (await database.SortedSetScoreAsync(store.Keys.State(JobState.Processing), id)).Should().Be(seq);
        (await database.ListRangeAsync(store.Keys.Working(_queue, _node))).Select(v => (string)v!).Should().Equal(id);
        (await database.HashGetAsync(store.Keys.Running, _queue)).Should().Be(1, "the queue's limit counts the run again");
        (await database.StringGetAsync(store.Keys.Concurrency("tenant-42"))).Should().Be(1, "the concurrency key counts the run again");
        (await database.HashGetAsync(store.Keys.LongRunning, _node)).Should().Be(1);
        (await database.SetContainsAsync(store.Keys.Queues, _queue)).Should().BeTrue();
        var occurrenceId = claim["occurrence"];
        (await database.HashGetAsync(store.Keys.Occurrences(_recurring), occurrenceId)).Should().Be($"1:{claim["created"]}:{id}:");
        (await database.SortedSetScoreAsync(store.Keys.ActiveOccurrences(_recurring), occurrenceId)).Should().Be(double.Parse(occurrenceId, CultureInfo.InvariantCulture), "overlap counts the occurrence as active");
        (await EntriesAsync(store, id)).Should().BeEquivalentTo(entries, "the job is back in its index entries");
        (await database.ListLengthAsync(store.Keys.History(id))).Should().Be(0, "the history stays empty until the run ends");
        if (write == "progress")
        {
            var progress = (await store.GetJobAsync(job, Ct))!.Progress!;
            (progress.Fraction, progress.Message).Should().Be((0.5, "half way"), "the progress write lands on the re-created record");
        }

        var logged = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunRecordRecreated").Which;
        (logged.EventId.Id, logged.Level).Should().Be((4323, LogLevel.Warning));
        logged.Value("JobId").Should().Be(id);
        logged.Value("Namespace").Should().Be(StoreNamespace.Default);
        store.Runs.TryGet(token, out var run).Should().BeTrue();
        run!.LeaseExpiresAt.Should().Be(deadline, "the store remembers the re-created lease");
        (await store.RenewLeaseAsync(job, token, _lease, Ct)).Should().NotBeNull("the run goes on");
    }

    [Theory]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Writes))]
    public async Task ARecreatedRecord_LeavesOutTheBatchAndParentThatTheResetErased(string write)
    {
        var store = Worker();
        var member = (await store.CreateBatchAsync(new NewBatch("invoices", [new NewJob("PlainJob", "{}", _queue)], []), "client", Ct)).Members.Single().JobId;
        var steps = await store.CreateChainAsync([new NewJob("PlainJob", "{}", _queue), new NewJob("PlainJob", "{}", _queue)], "client", Ct);
        var first = (await store.ClaimJobByIdAsync(steps[0].JobId, _node, _lease, Ct)).Claimed!.LeaseToken;
        (await store.MarkJobSucceededAsync(steps[0].JobId, first, _node, null, null, Ct)).Should().NotBeNull();
        var continuation = steps[1].JobId;
        var tokens = new Dictionary<JobId, string>();
        foreach (var job in new[] { member, continuation })
        {
            tokens[job] = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        }

        (await HashAsync(store.Keys.Job(member))).Should().ContainKey("batch");
        (await HashAsync(store.Keys.Job(continuation))).Should().ContainKey("parent");
        await Scope.FlushAsync();

        foreach (var (job, token) in tokens)
        {
            (await WriteAsync(write, store, job, token)).Written.Should().BeTrue();

            (await HashAsync(store.Keys.Job(job))).Keys.Should().NotContain(["batch", "parent", "condition"]);
        }
    }

    [Theory]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Markers))]
    public async Task AWriteThatFindsItsRecordMissing_RecreatesItOnlyWhileTheMarkerIsMissingOrFlagged(string write, string marker, bool recreates)
    {
        var learned = marker.StartsWith("learned", StringComparison.Ordinal);
        var store = learned ? Worker() : Scope.CreateStore(loggerFactory: Factory);
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await EraseAsync(store, job, marker, seen);

        (bool Written, DateTimeOffset? Deadline) result = default;
        var lines = await CallRecording.RecordAsync(Scope, async () => result = await WriteAsync(write, store, job, token));

        result.Written.Should().Be(recreates, marker);
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Contain("recreate-run", "the store remembers the run, so the script decides");
        if (recreates)
        {
            (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Processing, marker);
        }
        else
        {
            ResetRuns.DataWrites(Scope, lines).Should().BeEmpty("a refused re-creation writes nothing");
            (await Server.AdminDatabase.KeyExistsAsync(store.Keys.Job(job))).Should().BeFalse(marker);
            _logs.Entries.Should().NotContain(e => e.EventId.Name == "RunRecordRecreated");
        }
    }

    [Theory]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "SCN-510")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Writes))]
    public async Task AWriteAfterTheLeasePassedByTheServersClock_RecreatesNothing_AndCancelsNothing_EvenWhileTheMarkerIsFlagged(string write)
    {
        var store = Worker();
        var client = Scope.CreateStore();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        var duplicate = (await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        await IdleClaimAsync(store);
        (await Scope.GenerationAsync()).IsFlagged.Should().BeTrue();
        Scope.PassTime(_lease + TimeSpan.FromSeconds(1));

        (bool Written, DateTimeOffset? Deadline) result = default;
        var lines = await CallRecording.RecordAsync(Scope, async () => result = await WriteAsync(write, store, job, token));

        result.Written.Should().BeFalse("the run's lease has passed by the call's time");
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Contain("recreate-run");
        ResetRuns.DataWrites(Scope, lines).Should().BeEmpty();
        (await Server.AdminDatabase.KeyExistsAsync(store.Keys.Job(job))).Should().BeFalse();
        (await client.GetJobAsync(duplicate, Ct))!.State.Should().Be(JobState.Enqueued, "nothing is cancelled");
        (await Server.AdminDatabase.StringGetAsync(store.Keys.Unique(_unique))).Should().Be(duplicate.Value, "the other job keeps the key");
    }

    [Theory]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Writes))]
    public async Task AWriteOfARunTheStoreDoesNotRemember_RecreatesNothing(string write)
    {
        var claimer = Worker();
        var other = Worker();
        var job = (await claimer.CreateJobAsync(new NewJob("PlainJob", "{}", _queue), "client", Ct)).JobId;
        var token = (await claimer.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await IdleClaimAsync(other);
        await Scope.FlushAsync();

        (bool Written, DateTimeOffset? Deadline) result = default;
        var lines = await CallRecording.RecordAsync(Scope, async () => result = await WriteAsync(write, other, job, token));

        result.Written.Should().BeFalse("only the store that claimed the run knows what its record held");
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().NotContain("recreate-run");
        (await Server.AdminDatabase.KeyExistsAsync(other.Keys.Job(job))).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "SCN-508")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Holders))]
    public async Task ARecreatedRecordsUniqueKey_IsTakenFromAHolderThatNeverRan_ByCancellingIt_AndAnActiveHolderRefusesTheRecreation(string write, string holder)
    {
        var store = Scope.CreateStore(loggerFactory: Factory);
        var client = Scope.CreateStore();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        var other = await HolderAsync(client, holder);
        var before = other is null ? null : await client.GetJobAsync(other, Ct);
        var cancels = holder is "Scheduled" or "Enqueued" or "Awaiting" or "Unroutable";
        var keeps = holder is "Processing" or "Failed";

        (await WriteAsync(write, store, job, token)).Written.Should().Be(!keeps, holder);

        var state = (await store.GetJobAsync(job, Ct))?.State;
        state.Should().Be(keeps ? null : JobState.Processing, "an active holder refuses the run's re-creation");
        (await Server.AdminDatabase.StringGetAsync(store.Keys.Unique(_unique))).Should().Be(keeps ? other!.Value : job.Value, holder);
        var duplicates = _logs.Entries.Where(e => e.EventId.Name == "DuplicateCancelledAfterReset").ToList();
        if (cancels)
        {
            (await client.GetJobAsync(other!, Ct))!.State.Should().Be(JobState.Cancelled);
            var cancelled = (await client.GetJobHistoryAsync(other!, Ct))![^1];
            (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node).Should().Be(
                (before!.State, JobState.Cancelled, JobTransitionReason.DuplicateAfterReset, _node), "the holder never ran and gives the key back to the run");
            var logged = duplicates.Should().ContainSingle().Which;
            (logged.EventId.Id, logged.Level).Should().Be((4324, LogLevel.Warning));
            logged.Value("CancelledJobId").Should().Be(other!.Value);
            logged.Value("JobId").Should().Be(job.Value);
            logged.Message.Should().NotContain(_unique, "the unique key is application data");
            logged.State!.Values.Should().NotContain(_unique);
        }
        else
        {
            duplicates.Should().BeEmpty();
            if (before is not null)
            {
                (await client.GetJobAsync(other!, Ct))!.State.Should().Be(before.State, "a holder that ran or finished is left as it is");
            }
        }

        (await ResetRuns.ActiveHoldersAsync(Scope, _unique)).Should().Equal([keeps ? other!.Value : job.Value], "no two active jobs hold one unique key");
        _logs.Entries.Where(e => e.EventId.Name == "RunRecordRecreated").Should().HaveCount(keeps ? 0 : 1);
    }

    /// <summary>
    /// A run's record erased outside a reset (an operator's delete or an eviction) frees its unique key for a second job,
    /// claimed while the store is Ready; after a later flush both runs re-assert. The first to renew re-creates its record
    /// and takes the key; the second finds it held by a Processing job and is refused, as a run whose record is gone.
    /// </summary>
    [Theory]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "REQ-522")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoRunsOfOneUniqueKey_ReassertingAfterAFlush_OnlyTheFirstIsRecreated(bool deletedRunFirst)
    {
        var first = Scope.CreateStore(loggerFactory: Factory);
        var second = Scope.CreateStore(loggerFactory: Factory);
        var deleted = (await first.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        var deletedToken = (await first.ClaimJobByIdAsync(deleted, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Server.AdminDatabase.KeyDeleteAsync(first.Keys.Job(deleted));
        var later = (await second.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        var laterToken = (await second.ClaimJobByIdAsync(later, "node-2", _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        (RedisJobStore Store, JobId Job, string Token)[] runs = [(first, deleted, deletedToken), (second, later, laterToken)];
        if (!deletedRunFirst)
        {
            Array.Reverse(runs);
        }

        var renewed = await runs[0].Store.RenewLeaseAsync(runs[0].Job, runs[0].Token, _lease, Ct);
        var refused = await runs[1].Store.RenewLeaseAsync(runs[1].Job, runs[1].Token, _lease, Ct);

        renewed.Should().NotBeNull("the first run to re-assert re-creates its record and takes the key");
        refused.Should().BeNull("the key is held by a Processing job, so the second run is treated as one whose record is gone");
        (await runs[0].Store.GetJobAsync(runs[0].Job, Ct))!.State.Should().Be(JobState.Processing);
        (await runs[1].Store.GetJobAsync(runs[1].Job, Ct)).Should().BeNull("a refused re-creation writes nothing");
        (await Server.AdminDatabase.StringGetAsync(first.Keys.Unique(_unique))).Should().Be(runs[0].Job.Value);
        (await ResetRuns.ActiveHoldersAsync(Scope, _unique)).Should().Equal([runs[0].Job.Value], "no two active jobs hold one unique key");
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunRecordRecreated").Which.Value("JobId").Should().Be(runs[0].Job.Value);
    }

    [Fact]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-130")]
    public async Task AHolderThatChangesBetweenTheStoresReadAndTheScript_IsReadAgain_AndTheNewHolderIsCancelled()
    {
        var client = Scope.CreateStore();
        JobId? duplicate = null;
        JobId? replacement = null;
        RedisKey? watched = null;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeScript: async keys =>
        {
            if (watched is { } key && keys.Length > 4 && keys[0] == key)
            {
                watched = null;
                (await client.CancelJobAsync(duplicate!, "operator", Ct)).Should().NotBeNull();
                replacement = (await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
            }
        });
        var store = Scope.CreateStore(hooked, loggerFactory: Factory);
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        duplicate = (await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique), "client", Ct)).JobId;
        watched = store.Keys.Job(job);

        var lines = await CallRecording.RecordAsync(Scope, async () => (await store.RenewLeaseAsync(job, token, _lease, Ct)).Should().NotBeNull());

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Where(s => s == "recreate-run").Should().HaveCount(2, "the first call found another holder than the store read and answered STALE");
        replacement.Should().NotBeNull();
        (await client.GetJobHistoryAsync(duplicate, Ct))![^1].Reason.Should().Be(JobTransitionReason.Cancelled, "the operator cancelled it");
        (await client.GetJobHistoryAsync(replacement!, Ct))![^1].Reason.Should().Be(JobTransitionReason.DuplicateAfterReset, "the holder read again is cancelled");
        (await Server.AdminDatabase.StringGetAsync(store.Keys.Unique(_unique))).Should().Be(job.Value);
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "DuplicateCancelledAfterReset").Which.Value("CancelledJobId").Should().Be(replacement!.Value);
        (await ResetRuns.ActiveHoldersAsync(Scope, _unique)).Should().Equal([job.Value]);
    }

    [Theory]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "TECH-130")]
    [Trait("Req", "TECH-56")]
    [MemberData(nameof(Writes))]
    public async Task ARecreatedRecord_EntersItsTagsAmongTheNamespacesTags_AndATagAlreadyBackInUseKeepsItsScore(string write)
    {
        var store = Worker();
        var client = Scope.CreateStore();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, tags: ["billing", "team:ops"]), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, tags: ["team:ops"]), "client", Ct);

        (await WriteAsync(write, store, job, token)).Written.Should().BeTrue();

        await TagRegistry.ShouldHoldAsync(Server.AdminDatabase, store.Keys, ("team:ops", 1), ("billing", 2));
        (await store.GetTagSummariesAsync(new TagSummaryPage(10), Ct)).Tags.Select(t => (t.Tag, t.Jobs)).Should().Equal(
            [("team:ops", 2L), ("billing", 1L)], "the re-created run is filed under both its tags again");
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _logs.Dispose();
    }

    private RedisJobStore Worker()
    {
        var store = Scope.CreateStore(loggerFactory: Factory);
        store.WorkerStarting();
        return store;
    }

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], _lease), TestContext.Current.CancellationToken);

    private static async Task<(bool Written, DateTimeOffset? Deadline)> WriteAsync(string write, RedisJobStore store, JobId job, string token)
    {
        var ct = TestContext.Current.CancellationToken;
        if (write == "renew")
        {
            var deadline = await store.RenewLeaseAsync(job, token, _lease, ct);
            return (deadline is not null, deadline);
        }

        return (await store.SetJobProgressAsync(job, token, 0.5, "half way", ct), null);
    }

    /// <summary>
    /// Erases the run's record as <paramref name="marker"/> says: a flush that leaves the marker so (written back on the
    /// admin connection), or an operator's delete of the job's hash alone. <paramref name="seen"/> is the marker the
    /// claim read.
    /// </summary>
    private async Task EraseAsync(RedisJobStore store, JobId job, string marker, long seen)
    {
        if (marker.StartsWith("unchanged", StringComparison.Ordinal))
        {
            // The job's hash and its count in the queue's running jobs, which the after-test checks compare.
            await Server.AdminDatabase.KeyDeleteAsync(store.Keys.Job(job));
            await Server.AdminDatabase.HashDeleteAsync(store.Keys.Running, _queue);
            return;
        }

        if (marker.StartsWith("learned", StringComparison.Ordinal))
        {
            // Another node's reset, which this worker joins; the marker is then back as the claim read it.
            await Scope.WriteGenerationAsync(seen, seen, seen);
            await IdleClaimAsync(store);
            _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "StoreReconciliationJoined");
        }

        await Scope.FlushAsync();
        switch (marker)
        {
            case "flagged":
                await Scope.WriteGenerationAsync(seen, seen, seen);
                break;
            case "older, flagged":
                await Scope.WriteGenerationAsync(seen - _earlier, seen - _earlier, seen - _earlier);
                break;
            case "older, unflagged":
                await Scope.WriteGenerationAsync(seen - _earlier, null, seen - _earlier);
                break;
            case "a later last reset, unflagged":
                await Scope.WriteGenerationAsync(seen + _earlier, null, seen + _earlier);
                break;
            case "learned by the node, unflagged":
                await Scope.WriteGenerationAsync(seen, null, seen);
                break;
        }
    }

    /// <summary>
    /// A job of the unique key in the state named, made after the flush by <paramref name="client"/>; null for "none".
    /// A job that ran is made while the marker is unflagged, which is then flagged again, as a later reset would.
    /// </summary>
    private async Task<JobId?> HolderAsync(RedisJobStore client, string holder)
    {
        var unique = new NewJob("PlainJob", "{}", _queue, uniqueKey: _unique);
        switch (holder)
        {
            case "none":
                return null;
            case "Scheduled":
                return (await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, delay: TimeSpan.FromHours(1), uniqueKey: _unique), "client", Ct)).JobId;
            case "Awaiting":
                var parent = (await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue), "client", Ct)).JobId;
                return (await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, parentId: parent, uniqueKey: _unique), "client", Ct)).JobId;
            case "Unroutable":
                var parked = (await client.CreateJobAsync(unique, "client", Ct)).JobId;
                Scope.PassTime(TimeSpan.FromSeconds(2));
                (await client.MarkUnroutableJobsAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 10, "sweeper", Ct)).Should().ContainSingle();
                return parked;
            case "Cancelled":
                var finished = (await client.CreateJobAsync(unique, "client", Ct)).JobId;
                (await client.CancelJobAsync(finished, "operator", Ct)).Should().NotBeNull();
                await Server.AdminDatabase.StringSetAsync(client.Keys.Unique(_unique), finished.Value);
                return finished;
            case "gone":
                await Server.AdminDatabase.StringSetAsync(client.Keys.Unique(_unique), "0000000000000000999");
                return null;
            case "Processing" or "Failed":
                var now = await Server.ServerMicrosecondsAsync();
                await Scope.WriteGenerationAsync(now, null, now);
                var ran = (await client.CreateJobAsync(unique, "client", Ct)).JobId;
                var token = (await client.ClaimJobByIdAsync(ran, "node-2", _lease, Ct)).Claimed!.LeaseToken;
                if (holder == "Failed")
                {
                    (await client.MarkJobFailedAsync(
                        ran, token, "node-2", new JobFailure("System.InvalidOperationException", "it failed", "at Somewhere()"), TimeSpan.FromHours(1),
                        JobTransitionReason.Failed, null, Ct)).Should().NotBeNull();
                }

                await Scope.WriteGenerationAsync(now, now, now);
                return ran;
            default:
                return (await client.CreateJobAsync(unique, "client", Ct)).JobId;
        }
    }

    /// <summary>The re-created hash: the claim's fields, but those the reset made stale, Processing under the new lease.</summary>
    private static Dictionary<string, string> Expected(Dictionary<string, string> claim, long callTime, long deadline)
    {
        var expected = claim
            .Where(f => f.Key is not ("batch" or "parent" or "condition" or "cancel" or "log-size") && !f.Key.StartsWith("progress", StringComparison.Ordinal)
                && !f.Key.StartsWith("detached:", StringComparison.Ordinal))
            .ToDictionary(StringComparer.Ordinal);
        expected["state"] = "2";
        expected["changed"] = RedisText.Integer(callTime);
        expected["lease-expires"] = RedisText.Integer(deadline);
        return expected;
    }

    private Task<Dictionary<string, string>> HashAsync(RedisKey key) => ResetRuns.HashAsync(Server.AdminDatabase, key);

    /// <summary>The job's index entries, each with whether its index holds the job.</summary>
    private async Task<Dictionary<string, bool>> EntriesAsync(RedisJobStore store, string id)
    {
        var entries = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in await Server.AdminDatabase.SetMembersAsync(store.Keys.Entries(id)))
        {
            entries[(string)entry!] = await Server.AdminDatabase.SortedSetScoreAsync(store.Keys.Namespace((string)entry!), id) is not null;
        }

        return entries;
    }

    private static MonitorLine LastCall(IReadOnlyList<AttributedLine> lines, string script) =>
        CallRecording.Scripts(lines).Last(l => CallRecording.ScriptName(l) == script);
}
