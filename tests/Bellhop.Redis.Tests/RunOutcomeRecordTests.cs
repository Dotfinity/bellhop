using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The recreate-run script's mode 'outcome', through the store's ends of a run whose job's record a reset erased, and the
/// store's memory of the runs it claimed, against a real server: a success, a failure or a cancellation keeps its outcome
/// in a minimal record exactly when the store was reset since the claim, and is refused, writing nothing, otherwise; a
/// hand-back writes nothing; a run that re-created its record ends as usual; and the store forgets a run once an end of it
/// has a reply, or a day after its lease ended.
/// </summary>
public sealed class RunOutcomeRecordTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string Node = "node-1";
    private const string Finisher = "node-2";
    private const string Queue = "mail";
    private const long Earlier = 60_000_000;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private readonly CapturingLoggerProvider _logs = new();
    private ILoggerFactory? _factory;

    /// <summary>What the store finds of the marker after the run's record was erased, and whether that is a reset since the claim.</summary>
    public static TheoryData<string, bool> Markers => new()
    {
        { "missing", true },
        { "flagged", true },
        { "older", true },
        { "a later last reset", true },
        { "learned by the node", true },
        { "replaced by this end's own read", true },
        { "unchanged, the record deleted by an operator", false },
        { "the first marker's, the record deleted by an operator", false },
    };

    public static TheoryData<string> Ends => new("succeed", "retry", "dead", "cancel");

    private ILoggerFactory Factory => _factory ??= LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    [Theory]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Ends))]
    public async Task AnEndThatFindsItsRecordErasedByAFlush_KeepsItsOutcomeInAMinimalRecord_RecreatedAfterReset(string end)
    {
        var store = Worker();
        var job = (await store.CreateJobAsync(
            new NewJob("PlainJob", "{\"to\":\"ada\"}", Queue, uniqueKey: "invoice-7", concurrencyKey: "tenant-42", tags: ["billing"]), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, Lease, Ct)).Claimed!.LeaseToken;
        var claim = await HashAsync(store.Keys.Job(job));
        await Scope.FlushAsync();

        ResolvedContinuations? ended = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => ended = await EndAsync(end, store, job, token));

        ended.Should().Be(ResolvedContinuations.None, "the outcome was kept");
        var callTime = CallRecording.Time(CallRecording.Scripts(lines).Last(l => CallRecording.ScriptName(l) == "recreate-run"));
        var state = end switch
        {
            "succeed" => JobState.Succeeded,
            "cancel" => JobState.Cancelled,
            _ => JobState.DeadLettered,
        };
        var info = (await store.GetJobAsync(job, Ct))!;
        (info.Id, info.Name, info.State, info.Queue, info.Payload, info.UniqueKey).Should().Be((job, "PlainJob", state, Queue, "{\"to\":\"ada\"}", "invoice-7"));
        (info.LeaseOwner, info.LeaseExpiresAt, info.RetryAt).Should().Be((null, null, null), "a failure is not retried: no retry schedule survived");
        var history = (await store.GetJobHistoryAsync(job, Ct))!.Should().ContainSingle().Which;
        (history.From, history.To, history.Reason, history.Node, history.At).Should().Be(
            (JobState.Processing, state, JobTransitionReason.RecreatedAfterReset, Finisher, RedisText.Time(callTime)));
        if (end is "retry" or "dead")
        {
            (history.Failure!.ExceptionType, history.Failure.Message, history.Failure.StackTrace).Should().Be((Failure.ExceptionType, Failure.Message, Failure.StackTrace));
        }
        else
        {
            history.Failure.Should().BeNull();
        }

        var database = Server.AdminDatabase;
        var id = job.Value;
        (await database.SortedSetScoreAsync(store.Keys.State(state), id)).Should().Be(double.Parse(claim["seq"], CultureInfo.InvariantCulture));
        (await database.SortedSetScoreAsync(store.Keys.Finished(state), id)).Should().Be(callTime);
        (await database.SortedSetScoreAsync(store.Keys.AllJobs, id)).Should().NotBeNull("the job is back in its index entries");
        var retention = state switch
        {
            JobState.Succeeded => new BellhopOptions().RetentionSucceeded,
            JobState.Cancelled => new BellhopOptions().RetentionCancelled,
            _ => new BellhopOptions().RetentionDeadLettered,
        } + RedisJobStore.ExpiryGrace;
        foreach (var key in new[] { store.Keys.Job(job), store.Keys.History(id) })
        {
            (await database.KeyTimeToLiveAsync(key))!.Value.Should().BeCloseTo(retention, TimeSpan.FromMinutes(1), "the state's retention applies to {0}", key);
        }

        (await database.KeyExistsAsync(store.Keys.Unique("invoice-7"))).Should().BeFalse("the minimal record holds no unique key");
        (await database.KeyExistsAsync(store.Keys.Concurrency("tenant-42"))).Should().BeFalse("nor a concurrency slot");
        (await HashAsync(store.Keys.Job(job))).Keys.Should().NotContain(["lease-owner", "lease-token", "lease-expires"]);
        var logged = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunOutcomeRecreated").Which;
        (logged.EventId.Id, logged.Level).Should().Be((4325, LogLevel.Warning));
        (logged.Value("JobId"), logged.Value("JobName"), logged.Value("State")).Should().Be((id, "PlainJob", state));
        store.Runs.TryGet(token, out _).Should().BeFalse("the end got its reply");
    }

    [Theory]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Markers))]
    public async Task AnEndThatFindsItsRecordMissing_KeepsItsOutcomeExactlyWhenTheStoreWasResetSinceTheClaim(string marker, bool keeps)
    {
        var worker = marker is "learned by the node" or "replaced by this end's own read";
        var store = worker ? Worker() : Scope.CreateStore(loggerFactory: Factory);
        if (marker.StartsWith("the first marker's", StringComparison.Ordinal))
        {
            // A first marker whose reconciliation ended: the lowest value, unflagged, with its last reset.
            await Scope.WriteGenerationAsync(0, null, await Server.ServerMicrosecondsAsync());
        }

        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, Lease, Ct)).Claimed!.LeaseToken;
        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await EraseAsync(store, job, marker, seen);

        ResolvedContinuations? ended = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => ended = await EndAsync("succeed", store, job, token));

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Contain("recreate-run");
        if (keeps)
        {
            ended.Should().NotBeNull(marker);
            (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Succeeded, marker);
            (await store.GetJobHistoryAsync(job, Ct))!.Should().ContainSingle().Which.Reason.Should().Be(JobTransitionReason.RecreatedAfterReset);
            _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunOutcomeRecreated");
        }
        else
        {
            ended.Should().BeNull("the end is refused as for a stale token");
            ResetRuns.DataWrites(Scope, lines).Should().BeEmpty(marker);
            (await Server.AdminDatabase.KeyExistsAsync(store.Keys.Job(job))).Should().BeFalse(marker);
            _logs.Entries.Should().NotContain(e => e.EventId.Name == "RunOutcomeRecreated");
        }

        store.Runs.TryGet(token, out _).Should().BeFalse("the end got its reply either way");
    }

    [Fact]
    [Trait("Req", "REQ-521")]
    public async Task AHandBackAtShutdown_OfARunWhoseRecordAFlushErased_WritesNothing()
    {
        var store = Worker();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, Lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();

        var released = true;
        var lines = await CallRecording.RecordAsync(Scope, async () => released = await store.ReleaseJobAsync(job, token, Finisher, Ct));

        released.Should().BeFalse();
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().NotContain("recreate-run");
        ResetRuns.DataWrites(Scope, lines).Should().BeEmpty();
        (await Server.AdminDatabase.KeyExistsAsync(store.Keys.Job(job))).Should().BeFalse();
        store.Runs.TryGet(token, out _).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "REQ-522")]
    public async Task ARunWhoseRenewalRecreatedItsRecord_EndsAsUsual_WithNoMinimalRecord()
    {
        var store = Worker();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue, uniqueKey: "invoice-7"), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, Lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        (await store.RenewLeaseAsync(job, token, Lease, Ct)).Should().NotBeNull();

        var lines = await CallRecording.RecordAsync(Scope, async () => (await store.MarkJobSucceededAsync(job, token, Finisher, null, Ct)).Should().NotBeNull());

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Contain("end-runs").And.NotContain("recreate-run");
        var history = (await store.GetJobHistoryAsync(job, Ct))!.Should().ContainSingle().Which;
        (history.From, history.To, history.Reason).Should().Be((JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded));
        _logs.Entries.Should().NotContain(e => e.EventId.Name == "RunOutcomeRecreated");
        (await Server.AdminDatabase.KeyExistsAsync(store.Keys.Unique("invoice-7"))).Should().BeFalse("the run gave its re-created key up as any run does");
        store.Runs.TryGet(token, out _).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "SCN-510")]
    public async Task Scn510_ARunWhoseLeaseExpiredDuringTheReconciliationWithoutRenewing_KeepsItsOutcome_WhenItsHandlerEndsBeforeItsNextRenewal()
    {
        // The case of SCN-510 that ships: the handler ends before the run's next renewal tick. A run whose renewal the store
        // refuses is detached by the core, which records no outcome for it, so it never reaches this end.
        var leaseDuration = TimeSpan.FromSeconds(2);
        var store = Scope.CreateStore(loggerFactory: Factory, bellhop: new BellhopOptions { LeaseDuration = leaseDuration });
        store.WorkerStarting();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, leaseDuration, Ct)).Claimed!.LeaseToken;
        var claimed = await Scope.GenerationAsync();
        await Scope.FlushAsync();
        await IdleClaimAsync(store);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        Scope.PassTime(leaseDuration + TimeSpan.FromSeconds(1));
        store.Reseeded(store.ReseedPassStarting());
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Node, ["PlainJob"]), Ct);
        store.Readiness.State.Should().Be(RedisStoreState.Ready, "the reconciliation ended without the run re-asserting");
        var marker = await Scope.GenerationAsync();
        marker.IsFlagged.Should().BeFalse();
        marker.LastReset.Should().BeGreaterThan(claimed.LastReset!.Value);

        var ended = await store.MarkJobSucceededAsync(job, token, Finisher, null, Ct);

        ended.Should().Be(ResolvedContinuations.None);
        (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Succeeded);
        (await store.GetJobHistoryAsync(job, Ct))!.Should().ContainSingle().Which.Reason.Should().Be(JobTransitionReason.RecreatedAfterReset);
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunOutcomeRecreated");
    }

    [Fact]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "TECH-130")]
    public async Task AnEndThatFailsOnTheWay_KeepsTheRunRemembered_SoItsRetryStillKeepsTheOutcome()
    {
        var failing = false;
        RedisKey? jobKey = null;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeScript: keys =>
            Volatile.Read(ref failing) && jobKey is { } watched && keys.Length > 0 && keys[0] == watched
                ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown)
                : Task.CompletedTask);
        var store = Scope.CreateStore(hooked, loggerFactory: Factory);
        store.WorkerStarting();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, Lease, Ct)).Claimed!.LeaseToken;
        jobKey = store.Keys.Job(job);
        await Scope.FlushAsync();
        Volatile.Write(ref failing, true);

        await FluentActions.Awaiting(() => store.MarkJobSucceededAsync(job, token, Finisher, null, Ct)).Should().ThrowAsync<RedisConnectionException>();

        store.Runs.TryGet(token, out _).Should().BeTrue("the end had no reply, and the core may try it again");
        Volatile.Write(ref failing, false);
        (await store.MarkJobSucceededAsync(job, token, Finisher, null, Ct)).Should().Be(ResolvedContinuations.None);
        (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Succeeded);
        store.Runs.TryGet(token, out _).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "TECH-130")]
    public async Task AnEndWhoseRecordAFlushErasesAfterItsRead_KeepsItsOutcomeInAMinimalRecord()
    {
        var flushing = 0;
        RedisKey? jobKey = null;
        RedisKey? leases = null;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeScript: async keys =>
        {
            // The end-runs call alone begins with the lease set and names the job's hash among its keys.
            if (jobKey is { } watched && leases is { } first && keys.Length > 0 && keys[0] == first && keys.Contains(watched)
                && Interlocked.Exchange(ref flushing, 0) == 1)
            {
                await Scope.FlushAsync();
            }
        });
        var store = Scope.CreateStore(hooked, loggerFactory: Factory);
        store.WorkerStarting();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, Node, Lease, Ct)).Claimed!.LeaseToken;
        jobKey = store.Keys.Job(job);
        leases = store.Keys.Leases;
        Volatile.Write(ref flushing, 1);

        var ended = await store.MarkJobSucceededAsync(job, token, Finisher, null, Ct);

        Volatile.Read(ref flushing).Should().Be(0, "the flush ran between the read and the end-runs script");
        ended.Should().Be(ResolvedContinuations.None, "the outcome was kept");
        (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Succeeded);
        var history = (await store.GetJobHistoryAsync(job, Ct))!.Should().ContainSingle().Which;
        (history.From, history.To, history.Reason, history.Node).Should().Be(
            (JobState.Processing, JobState.Succeeded, JobTransitionReason.RecreatedAfterReset, Finisher));
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunOutcomeRecreated");
        store.Runs.TryGet(token, out _).Should().BeFalse("the end got its reply");
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    [Trait("Req", "REQ-521")]
    public async Task AClaim_ForgetsTheRunsWhoseLeaseEndedMoreThanADayAgo_AndKeepsTheOthers()
    {
        var store = Scope.CreateStore();
        var jobs = (await store.CreateJobsAsync(
            [new NewJob("PlainJob", "{}", Queue), new NewJob("PlainJob", "{}", Queue), new NewJob("PlainJob", "{}", Queue)], "client", Ct)).Select(c => c.JobId).ToList();
        var first = (await store.ClaimJobByIdAsync(jobs[0], Node, Lease, Ct)).Claimed!.LeaseToken;
        Scope.PassTime(TimeSpan.FromDays(1));

        var second = (await store.ClaimJobByIdAsync(jobs[1], Node, Lease, Ct)).Claimed!.LeaseToken;

        store.Runs.TryGet(first, out _).Should().BeTrue("its lease ended less than a day ago");

        Scope.PassTime(Lease + TimeSpan.FromSeconds(1));
        var third = await store.ClaimJobAsync(new JobClaim(Node, [Queue], ["PlainJob"], Lease), Ct);

        third!.Job.Id.Should().Be(jobs[2]);
        store.Runs.TryGet(first, out _).Should().BeFalse("its lease ended more than a day before this claim");
        store.Runs.TryGet(second, out _).Should().BeTrue();
        store.Runs.TryGet(third.LeaseToken, out _).Should().BeTrue();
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
        store.ClaimJobAsync(new JobClaim(Node, ["idle"], ["PlainJob"], Lease), TestContext.Current.CancellationToken);

    private static Task<ResolvedContinuations?> EndAsync(string end, RedisJobStore store, JobId job, string token)
    {
        var ct = TestContext.Current.CancellationToken;
        return end switch
        {
            "succeed" => store.MarkJobSucceededAsync(job, token, Finisher, null, ct),
            "retry" => store.MarkJobFailedAsync(job, token, Finisher, Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed, null, ct),
            "dead" => store.MarkJobFailedAsync(job, token, Finisher, Failure, null, JobTransitionReason.AttemptsExhausted, null, ct),
            _ => store.MarkJobCancelledAsync(job, token, Finisher, null, null, ct),
        };
    }

    /// <summary>
    /// Erases the run's record as <paramref name="marker"/> says: a flush that leaves the marker so (written back on the
    /// admin connection), or an operator's delete of the job's hash alone. <paramref name="seen"/> is the marker the
    /// claim read.
    /// </summary>
    private async Task EraseAsync(RedisJobStore store, JobId job, string marker, long seen)
    {
        if (marker.Contains("deleted by an operator", StringComparison.Ordinal))
        {
            // The job's hash and its count in the queue's running jobs, which the after-test checks compare.
            await Server.AdminDatabase.KeyDeleteAsync(store.Keys.Job(job));
            await Server.AdminDatabase.HashDeleteAsync(store.Keys.Running, Queue);
            return;
        }

        var lastReset = (await Scope.GenerationAsync()).LastReset!.Value;
        if (marker == "learned by the node")
        {
            // Another node's reset, which this worker joins; the marker is then back as the claim read it.
            await Scope.WriteGenerationAsync(seen, seen, lastReset);
            await IdleClaimAsync(store);
            _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "StoreReconciliationJoined");
        }

        await Scope.FlushAsync();
        switch (marker)
        {
            case "flagged":
                await Scope.WriteGenerationAsync(seen, seen, lastReset);
                break;
            case "older":
                await Scope.WriteGenerationAsync(seen - Earlier, null, lastReset - Earlier);
                break;
            case "a later last reset":
                await Scope.WriteGenerationAsync(seen, null, lastReset + 1);
                break;
            case "learned by the node":
                await Scope.WriteGenerationAsync(seen, null, lastReset);
                break;
        }
    }

    private Task<Dictionary<string, string>> HashAsync(RedisKey key) => ResetRuns.HashAsync(Server.AdminDatabase, key);
}
