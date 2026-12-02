using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The scenarios of a recovery from a reset, each named after it, with LeaseDuration lowered to a few seconds so the
/// reconciliation's wait passes in real time on the server's clock: runs whose records a flush erased,
/// which re-create them with their concurrency-key hold or unique key before claims resume, and cancel a duplicate that
/// took the key during the pause; a second flush that restarts the wait; and a run whose lease expired during one
/// reconciliation, which a later flush does not bring back. The hosts' clocks are fakes the test moves to drive their
/// loops; the stores are driven call by call.
/// </summary>
public sealed class ResetRecoveryScenarioTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string Queue = "default";
    private const string Tenant = "tenant42";
    private const string Invoice = "invoice7";
    private const string Nightly = "nightly-cleanup";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private readonly List<ResetNode> _nodes = [];

    [Fact]
    [Trait("Req", "SCN-504")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-526")]
    public async Task Scn504_ARunKeepsItsConcurrencyKeyHoldAcrossAFlush()
    {
        var leaseDuration = TimeSpan.FromSeconds(3);
        var hold = new JobHold();
        await using var n1 = WorkerHost(leaseDuration, b => b.AddJob<HeldJob, HeldJobHandler>().Services.AddSingleton(hold));
        await n1.StartAsync();
        var store = (RedisJobStore)n1.Store;
        var j1 = (await n1.Client.EnqueueAsync(new HeldJob(), new EnqueueOptions { ConcurrencyKey = Tenant }, Ct)).JobId;
        await Pacing.HostsUntilAsync([n1], () => hold.Started.Task.IsCompleted, "n1 processes j1");
        await using var n2 = WorkerHost(leaseDuration);
        await n2.StartAsync();
        var store2 = (RedisJobStore)n2.Store;
        await Pacing.HostsUntilAsync([n1, n2], () => store2.Generation.LastSeen is not null, "n2 saw the marker");

        // n2 is driven alone until the marker is back, so it is the node that detects unless a renewal n1 had in flight
        // read first; either way one node reports the reset and j1's renewal re-creates its record.
        await Task.Delay(100, Ct);
        await Scope.FlushAsync();
        var j2 = (await n2.Client.EnqueueAsync(new PlainJob("bob@example.com", 2), new EnqueueOptions { ConcurrencyKey = Tenant }, Ct)).JobId;
        var free = (await n2.Client.EnqueueAsync(new PlainJob("eve@example.com", 3), ct: Ct)).JobId;
        await Pacing.HostsUntilAsync([n2], async () => !(await Scope.GenerationAsync()).IsMissing, "a node wrote the marker again");
        var reset = (await Scope.ResetAsync()).Reset!.Value;

        await Pacing.HostsUntilAsync(
            [n1, n2],
            async () =>
            {
                var marker = await Scope.GenerationAsync();
                var (first, second, other) = await StatesAsync(store, j1, j2, free);
                second.Should().Be(JobState.Enqueued, "j2 is never claimed beside j1");
                if (marker.IsFlagged)
                {
                    other.Should().Be(JobState.Enqueued, "no job is claimed while the marker is flagged");
                    return false;
                }

                first.Should().Be(JobState.Processing, "j1's renewal re-created its record before the flag was cleared");
                (await ConcurrencyAsync(store)).Should().Be(1, "j1 holds tenant42 again");
                return other == JobState.Succeeded;
            },
            "the flag was cleared and a job without the key ran");
        var cleared = await Server.ServerMicrosecondsAsync();
        await Pacing.HostsUntilServerTimeAsync(Server, [n1, n2], cleared + (2 * RedisText.Microseconds(leaseDuration)), async () =>
        {
            var (first, second, _) = await StatesAsync(store, j1, j2, free);
            (first, second).Should().Be((JobState.Processing, JobState.Enqueued), "after the clear j1 keeps tenant42 and j2 waits");
            (await ConcurrencyAsync(store)).Should().Be(1);
        });

        n1.Logged("StoreWasReset").Concat(n2.Logged("StoreWasReset")).Should().ContainSingle("one node reports the reset");
        n1.Logged("RunRecordRecreated").Should().ContainSingle().Which.Value("JobId").Should().Be(j1.Value);
        (await store.GetJobHistoryAsync(free, Ct))!.First(t => t.To == JobState.Processing).At
            .Should().BeOnOrAfter(RedisText.Time(reset) + leaseDuration, "no job was claimed while the marker was missing or flagged");

        hold.Release.SetResult();
        await Pacing.HostsUntilAsync([n1, n2], async () => (await store.GetJobAsync(j2, Ct))!.State == JobState.Succeeded, "j2 ran once j1 gave the key up");
        (await store.GetJobHistoryAsync(j2, Ct))!.First(t => t.To == JobState.Processing).At
            .Should().BeOnOrAfter((await store.GetJobHistoryAsync(j1, Ct))![^1].At, "j2 was claimed only after j1 ended");
    }

    [Fact]
    [Trait("Req", "SCN-507")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-523")]
    public async Task Scn507_ANodeThatFirstLooksAfterAFlush_DoesNotEndThePause()
    {
        var leaseDuration = TimeSpan.FromSeconds(1);
        var n1 = Node("n1", leaseDuration);
        var n2 = Node("n2", leaseDuration);
        var client = Scope.CreateStore();
        await n1.IdleClaimAsync();
        var seen = n1.Store.Generation.LastSeen!.Value;
        var j1 = await CreateAsync(client, concurrencyKey: Tenant);
        var token = (await n1.Store.ClaimJobByIdAsync(j1, n1.Name, Lease, Ct)).Claimed!.LeaseToken;
        n2.Store.Generation.LastSeen.Should().BeNull("n2 has started but not read the marker");

        await Scope.FlushAsync();
        var j2 = await CreateAsync(client, concurrencyKey: Tenant);
        var free = await CreateAsync(client);
        await n2.IdleClaimAsync();
        var first = await Scope.GenerationAsync();
        var firstRecord = await Scope.ResetAsync();
        await n1.IdleClaimAsync();
        var reset = await Scope.GenerationAsync();
        (await n1.Store.RenewLeaseAsync(j1, token, Lease, Ct)).Should().NotBeNull("j1's renewal re-creates its record");
        var recreated = await client.GetJobAsync(j1, Ct);
        var held = await ConcurrencyAsync(client);
        var claims = await ClaimUntilReadyAsync([n1, n2], j2, free);

        (first.Marker, first.Reconciling).Should().Be((0L, 0L), "n2 never saw a marker, so it writes the lowest value flagged as reconciling");
        n2.Logged("StoreInitialised").Should().ContainSingle();
        firstRecord.Should().Be(ResetHash.None, "a first marker records no reset");
        reset.Marker.Should().BePositive();
        reset.IsFlagged.Should().BeTrue("n1 found the lowest value older than the one it saw and wrote a new flagged value");
        n1.Logged("StoreWasReset").Should().ContainSingle().Which.Value("LastSeen").Should().Be(seen);
        n2.Logged("StoreWasReset").Should().BeEmpty("one StoreWasReset event is logged");
        n2.Logged("StoreReconciliationJoined").Should().NotBeEmpty("n2 joins n1's value");
        recreated!.State.Should().Be(JobState.Processing);
        held.Should().Be(1, "the re-created record holds tenant42");
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(reset.Marker!.Value));
        claims.Should().Equal([free], "only the job without the key is claimed, and only once the pause ended");
        (await client.GetJobHistoryAsync(free, Ct))!.First(t => t.To == JobState.Processing).At
            .Should().BeOnOrAfter(RedisText.Time(reset.Marker!.Value) + leaseDuration);
        (await client.GetJobAsync(j1, Ct))!.State.Should().Be(JobState.Processing);
        (await ConcurrencyAsync(client)).Should().Be(1, "j1 holds tenant42 after the pause");
    }

    [Fact]
    [Trait("Req", "SCN-508")]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "INV-100")]
    public async Task Scn508_AUniqueKeyDuplicateCreatedDuringThePause_IsCancelled()
    {
        var leaseDuration = TimeSpan.FromSeconds(1);
        var n1 = Node("n1", leaseDuration);
        var client = Scope.CreateStore();
        await n1.IdleClaimAsync();
        var j1 = await CreateAsync(client, uniqueKey: Invoice);
        var token = (await n1.Store.ClaimJobByIdAsync(j1, n1.Name, Lease, Ct)).Claimed!.LeaseToken;
        var samples = new List<(string Step, IReadOnlyList<string> Holders)>();
        async Task SampleAsync(string step) => samples.Add((step, await ResetRuns.ActiveHoldersAsync(Scope, Invoice)));

        await Scope.FlushAsync();
        await SampleAsync("flushed");
        var created = await client.CreateJobAsync(new NewJob("PlainJob", "{}", Queue, uniqueKey: Invoice), "client", Ct);
        var j2 = created.JobId;
        await SampleAsync("j2 enqueued");
        await n1.IdleClaimAsync();
        await SampleAsync("detected");
        var lines = await CallRecording.RecordAsync(Scope, async () => (await n1.Store.RenewLeaseAsync(j1, token, Lease, Ct)).Should().NotBeNull());
        await SampleAsync("renewed");
        var claimed = new List<JobId>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (n1.Store.Readiness.State != RedisStoreState.Ready)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the reconciliation ends");
            n1.Reseed();
            if (await n1.ClaimAsync(Lease, Queue) is { } claim)
            {
                claimed.Add(claim.Job.Id);
            }

            await SampleAsync("claimed during the wait");
            await Task.Delay(100, Ct);
        }

        if (await n1.ClaimAsync(Lease, Queue) is { } after)
        {
            claimed.Add(after.Job.Id);
        }

        await SampleAsync("claimed after the clear");
        (await n1.Store.MarkJobSucceededAsync(j1, token, n1.Name, null, Ct)).Should().NotBeNull();
        await SampleAsync("j1 succeeded");
        if (await n1.ClaimAsync(Lease, Queue) is { } last)
        {
            claimed.Add(last.Job.Id);
        }

        created.Outcome.Should().Be(JobCreationOutcome.Created, "the store accepts j2 because the flush took the lock");
        samples.Select(s => s.Holders.Count).Should().AllSatisfy(c => c.Should().BeLessThanOrEqualTo(1), "at no moment do two active jobs hold invoice7: " + Describe(samples));
        samples.Select(s => (s.Step, string.Join(",", s.Holders))).Should().Equal(
            [
                ("flushed", ""),
                ("j2 enqueued", j2.Value),
                ("detected", j2.Value),
                ("renewed", j1.Value),
                .. samples.Where(s => s.Step == "claimed during the wait").Select(_ => ("claimed during the wait", j1.Value)),
                ("claimed after the clear", j1.Value),
                ("j1 succeeded", ""),
            ],
            "j2 holds the key only until j1's renewal re-creates j1");
        var writes = Writes(lines, client.Keys.Job(j2).ToString()).Concat(Writes(lines, client.Keys.Job(j1).ToString())).ToList();
        Writes(lines, client.Keys.Job(j2).ToString()).Should().NotBeEmpty("j2 is cancelled");
        Writes(lines, client.Keys.Job(j1).ToString()).Should().NotBeEmpty("j1 is re-created");
        writes.Select(w => w.Parent).Distinct().Should().ContainSingle("j2 is cancelled in the same write that re-creates j1");
        CallRecording.ScriptName(lines[writes[0].Parent].Line).Should().Be("recreate-run");
        var j2Info = (await client.GetJobAsync(j2, Ct))!;
        j2Info.State.Should().Be(JobState.Cancelled);
        var history = (await client.GetJobHistoryAsync(j2, Ct))!;
        history[^1].Reason.Should().Be(JobTransitionReason.DuplicateAfterReset, "the job shows why it was cancelled");
        history.Should().NotContain(t => t.To == JobState.Processing, "j2 was never claimed");
        claimed.Should().NotContain(j2);
        n1.Logged("DuplicateCancelledAfterReset").Should().ContainSingle().Which.Value("CancelledJobId").Should().Be(j2.Value);
    }

    [Fact]
    [Trait("Req", "SCN-509")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-523")]
    public async Task Scn509_ASecondFlushDuringReconciliation_RestartsTheWait()
    {
        var leaseDuration = TimeSpan.FromSeconds(3);
        var lease = RedisText.Microseconds(leaseDuration);
        var n1 = Node("n1", leaseDuration);
        var n2 = Node("n2", leaseDuration);
        var client = Scope.CreateStore();
        await n1.IdleClaimAsync();
        await n2.IdleClaimAsync();
        var j1 = await CreateAsync(client, concurrencyKey: Tenant);
        var token = (await n2.Store.ClaimJobByIdAsync(j1, n2.Name, Lease, Ct)).Claimed!.LeaseToken;

        await Scope.FlushAsync();
        await n1.IdleClaimAsync();
        var t1 = (await Scope.GenerationAsync()).Marker!.Value;
        var pass = n1.Store.ReseedPassStarting();
        (await n2.Store.RenewLeaseAsync(j1, token, Lease, Ct)).Should().NotBeNull("j1's renewal re-creates its record with its hold");
        (await ConcurrencyAsync(client)).Should().Be(1);
        await Pacing.ServerTimeAsync(Server, t1 + lease);

        long t2 = 0;
        JobId? waiting = null;
        JobId? free = null;
        var readsBeforeTheWait = new List<RedisStoreState>();
        List<JobId> claims = [];
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            await Scope.FlushAsync();
            waiting = await CreateAsync(client, concurrencyKey: Tenant);
            free = await CreateAsync(client);
            await n1.IdleClaimAsync();
            t2 = (await Scope.GenerationAsync()).Marker!.Value;
            (await n2.Store.RenewLeaseAsync(j1, token, Lease, Ct)).Should().NotBeNull("j1's renewal re-creates its record again");

            // n1 finishes the re-seeding it started before T2, then re-seeds again at once: neither ends the wait.
            n1.Store.Reseeded(pass);
            await n1.IdleClaimAsync();
            readsBeforeTheWait.Add(n1.Store.Readiness.State);
            n1.Reseed();
            await n1.IdleClaimAsync();
            readsBeforeTheWait.Add(n1.Store.Readiness.State);
            claims = await ClaimUntilReadyAsync([n1, n2], waiting!, free!);
        });

        var clears = lines.Where(l => l.Line is { IsLua: true, Command: "HDEL" } && l.Line.Arguments[1] == Scope.GenerationKey().ToString())
            .Select(l => CallRecording.Time(lines[l.Parent].Line)).ToList();
        var generationCalls = CallRecording.Scripts(lines).Where(l => CallRecording.ScriptName(l) == "generation").Select(CallRecording.Time).ToList();
        t2.Should().BeGreaterThan(t1);
        clears.Should().NotBeEmpty();
        clears.Should().AllSatisfy(c => c.Should().BeGreaterThanOrEqualTo(t2 + lease, "the impossible step never happens: the flag on T2 stays until one LeaseDuration after it"));
        generationCalls.Should().Contain(c => c > t2 && c < t2 + lease, "claims ran during the restarted wait");
        readsBeforeTheWait.Should().Equal([RedisStoreState.Reconciling, RedisStoreState.Reconciling], "finishing a re-seed does not clear the flag on T2 at once");
        n1.Logged("StoreWasReset").Select(e => e.Value("Marker")).Should().Equal(t1, t2);
        n1.Logged("RunRecordRecreated").Should().BeEmpty("n2's run, not n1's, re-created its record");
        n2.Logged("RunRecordRecreated").Should().HaveCount(2, "j1 re-asserted after each flush");
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(t2), "one record, of the later reset");
        claims.Should().Equal([free!], "the job with tenant42 is not claimed beside j1");
        (await ConcurrencyAsync(client)).Should().Be(1);
        (await client.GetJobAsync(j1, Ct))!.State.Should().Be(JobState.Processing);
    }

    [Fact]
    [Trait("Req", "SCN-510")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-507")]
    public async Task Scn510_ARunWhoseLeaseExpired_IsNotBroughtBackByALaterFlush()
    {
        var leaseDuration = TimeSpan.FromSeconds(2);
        var n1 = Node("n1", leaseDuration);
        var n2 = Node("n2", leaseDuration);
        var client = Scope.CreateStore();
        await n1.IdleClaimAsync();
        await n2.IdleClaimAsync();
        var occurrence = new NewOccurrence(Nightly, new NewJob("PlainJob", "{}", Queue), OverlapPolicy.Skip);
        var j1 = (await client.CreateOccurrenceAsync(occurrence, "client", Ct)).Job!.Id;
        var token = (await n2.Store.ClaimJobByIdAsync(j1, n2.Name, leaseDuration, Ct)).Claimed!.LeaseToken;

        await Scope.FlushAsync();
        await n1.IdleClaimAsync();
        var t1 = (await Scope.GenerationAsync()).Marker!.Value;
        n1.Reseed();
        await EndReconciliationAsync(n1, t1 + RedisText.Microseconds(leaseDuration));
        n2.Store.Runs.TryGet(token, out var run).Should().BeTrue();
        run!.LeaseExpiresAt.Should().BeLessThan(await Server.ServerMicrosecondsAsync(), "j1 never re-asserted, so its lease has expired");
        await Scope.FlushAsync();
        await n1.IdleClaimAsync();
        var t2 = await Scope.GenerationAsync();
        t2.IsFlagged.Should().BeTrue("n1 detected the second flush and wrote a new flagged marker");

        DateTimeOffset? renewed = DateTimeOffset.MinValue;
        var progressed = true;
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            renewed = await n2.Store.RenewLeaseAsync(j1, token, leaseDuration, Ct);
            progressed = await n2.Store.SetJobProgressAsync(j1, token, 0.5, "half way", Ct);
        });

        renewed.Should().BeNull("the impossible step never happens: j1's heartbeat re-creates nothing");
        progressed.Should().BeFalse("nor does its progress write");
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Contain("recreate-run", "the store remembers the run, so the script decides");
        ResetRuns.DataWrites(Scope, lines).Should().BeEmpty();
        (await Server.AdminDatabase.KeyExistsAsync(client.Keys.Job(j1))).Should().BeFalse();
        (await Server.AdminDatabase.SortedSetLengthAsync(client.Keys.ActiveOccurrences(Nightly))).Should().Be(0, "no occurrence of nightly-cleanup is active");
        n2.Logged("RunRecordRecreated").Should().BeEmpty();

        n1.Reseed();
        await EndReconciliationAsync(n1, t2.Marker!.Value + RedisText.Microseconds(leaseDuration));
        var next = await client.CreateOccurrenceAsync(occurrence, "client", Ct);
        next.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "j1 is not counted, so overlap Skip skips nothing");
        (await n1.Store.ClaimJobByIdAsync(next.Job!.Id, n1.Name, Lease, Ct)).Claimed.Should().NotBeNull();
        (await n2.Store.RenewLeaseAsync(j1, token, leaseDuration, Ct)).Should().BeNull("j1 never becomes a second occurrence beside the one claimed after the pause");
        (await Server.AdminDatabase.SortedSetLengthAsync(client.Keys.ActiveOccurrences(Nightly))).Should().Be(1);
    }

    public void Dispose()
    {
        foreach (var node in _nodes)
        {
            node.Dispose();
        }
    }

    private ResetNode Node(string name, TimeSpan leaseDuration)
    {
        var node = new ResetNode(Scope, name, leaseDuration);
        _nodes.Add(node);
        return node;
    }

    private RedisHost WorkerHost(TimeSpan leaseDuration, Action<BellhopBuilder>? configure = null) =>
        RedisHost.Create(
            b =>
            {
                b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker();
                configure?.Invoke(b);
            },
            new Dictionary<string, string?>
            {
                ["Bellhop:LeaseDuration"] = leaseDuration.ToString("c", CultureInfo.InvariantCulture),
                ["Bellhop:DefaultJobTimeout"] = "01:00:00",
            });

    private static async Task<JobId> CreateAsync(RedisJobStore store, string? concurrencyKey = null, string? uniqueKey = null) =>
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", Queue, uniqueKey: uniqueKey, concurrencyKey: concurrencyKey), "client", Ct)).JobId;

    private async Task<long> ConcurrencyAsync(RedisJobStore store) => (long)await Server.AdminDatabase.StringGetAsync(store.Keys.Concurrency(Tenant));

    /// <summary>The jobs' states; null for a job without a record, as a flush leaves a run until it re-creates its record.</summary>
    private static async Task<(JobState? First, JobState? Second, JobState? Third)> StatesAsync(RedisJobStore store, JobId first, JobId second, JobId third) =>
        ((await store.GetJobAsync(first, Ct))?.State, (await store.GetJobAsync(second, Ct))?.State, (await store.GetJobAsync(third, Ct))?.State);

    /// <summary>
    /// Every node claims from the queue, re-seeding once it reconciles, until every node is Ready and <paramref name="free"/>
    /// was claimed; a claim that took a job must have left the marker unflagged, and <paramref name="waiting"/> must stay
    /// Enqueued. The jobs the claims took.
    /// </summary>
    private async Task<List<JobId>> ClaimUntilReadyAsync(IReadOnlyList<ResetNode> nodes, JobId waiting, JobId free)
    {
        var claimed = new List<JobId>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (nodes.Any(n => n.Store.Readiness.State != RedisStoreState.Ready) || !claimed.Contains(free))
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the reconciliation ends and the free job is claimed within 30 seconds");
            foreach (var node in nodes)
            {
                if (await node.ClaimAsync(Lease, Queue) is { } claim)
                {
                    claimed.Add(claim.Job.Id);
                    (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse("a claim takes a job only once the flag is cleared");
                }

                if (node.Store.Readiness.State == RedisStoreState.Reconciling)
                {
                    node.Reseed();
                }
            }

            (await nodes[0].Store.GetJobAsync(waiting, Ct))!.State.Should().Be(JobState.Enqueued, "the job that waits for the key is never claimed");
            await Task.Delay(100, Ct);
        }

        return claimed;
    }

    /// <summary>Claims on the node until the server's clock passed <paramref name="waitEnd"/> and the node is Ready.</summary>
    private async Task EndReconciliationAsync(ResetNode node, long waitEnd)
    {
        await Pacing.ServerTimeAsync(Server, waitEnd);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (node.Store.Readiness.State != RedisStoreState.Ready)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the reconciliation ends");
            await node.IdleClaimAsync();
            await Task.Delay(50, Ct);
        }

        (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse();
    }

    private static IEnumerable<AttributedLine> Writes(IReadOnlyList<AttributedLine> lines, string key) =>
        lines.Where(l => l.Line.IsLua && l.Line.Command == "HSET" && l.Line.Arguments[1] == key);

    private static string Describe(IEnumerable<(string Step, IReadOnlyList<string> Holders)> samples) =>
        string.Join("; ", samples.Select(s => $"{s.Step}: [{string.Join(",", s.Holders)}]"));
}
