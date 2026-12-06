using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// One worker store whose claims, lease renewals and heartbeats are released at once through a gate, so their scripts run
/// back to back and their replies cross: around a reset, the node reports it once, joins nothing and starts one
/// reconciliation, even when the reset's own reply is taken in last; around the clear that ends it, the store ends it
/// once and stays Ready, even when replies that read the flag just before the clear are taken in after it. The replies
/// are held back by hooks on the store's multiplexer, and the wait is passed on the server's clock, not in real time.
/// </summary>
public sealed class ConcurrentGenerationReplyTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";
    private const int _claimsPerKind = 6;
    private const int _renewals = 6;
    private const int _heartbeats = 4;

    private static readonly TimeSpan _leaseDuration = new BellhopOptions().LeaseDuration;
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan _holdAtMost = TimeSpan.FromSeconds(10);

    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-509")]
    public async Task CallsReleasedTogether_AfterTheMarkerWent_ReportOneReset_JoinNothing_AndStartOneReconciliation()
    {
        using var factory = Factory();
        var holding = false;
        var heldUntilAFlaggedReply = false;
        RedisJobStore? store = null;
        long? seen = null;

        // The reset's reply is taken in only once a reply that read the value it wrote was.
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), afterReply: async (keys, reply) =>
        {
            if (Volatile.Read(ref holding) && keys.Contains(Scope.GenerationKey()) && RedisGenerationRead.From(((RedisResult[])reply!)[0]).Reset)
            {
                heldUntilAFlaggedReply = await UntilAsync(() => store!.Generation.LastSeen != seen);
            }
        });
        store = Scope.CreateStore(hooked, loggerFactory: factory);
        store.WorkerStarting();
        var leases = await ClaimJobsAsync(store);
        seen = store.Generation.LastSeen;
        var before = store.ReseedPassStarting();
        await Scope.RemoveGenerationAsync();

        Volatile.Write(ref holding, true);
        await ReleaseTogetherAsync(store, leases);
        Volatile.Write(ref holding, false);

        heldUntilAFlaggedReply.Should().BeTrue("a reply that ran behind the reset was taken in before the reset's");
        var reset = await Scope.GenerationAsync();
        Named("StoreWasReset").Should().ContainSingle().Which.Value("LastSeen").Should().Be(seen);
        Named("StoreReconciliationJoined").Should().BeEmpty("every flagged reply read the value this node's own call wrote");
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        store.Generation.Reconciling.Should().Be(reset.Marker);
        var pass = store.ReseedPassStarting();
        pass.Should().Be(before + 1, "the calls started one reconciliation");

        store.Reseeded(pass);
        Scope.PassTime(_leaseDuration);
        await store.ClaimJobAsync(IdleClaim(), Ct);

        store.Readiness.State.Should().Be(RedisStoreState.Ready, "the one pass re-seeded the one start");
        Named("StoreReconciled").Should().ContainSingle().Which.Value("Marker").Should().Be(reset.Marker);
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-530")]
    public async Task CallsReleasedTogether_AsTheClearFallsDue_EndTheReconciliationOnce_AndLeaveTheStoreReady()
    {
        using var factory = Factory();
        var holding = false;
        var renewed = 0;
        var crossedTheClear = 0;
        var renewalsRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RedisJobStore? store = null;
        HashSet<RedisKey> leasedJobs = [];

        // The generation scripts, the clear among them, run only once every renewal ran, and the renewals' replies, which
        // read the flag, are taken in only once the store is Ready again.
        var hooked = HookedMultiplexer.Wrap(
            await Scope.ConnectAsync(),
            beforeScript: async keys =>
            {
                if (Volatile.Read(ref holding) && keys is [var generation, _] && generation == Scope.GenerationKey())
                {
                    await renewalsRan.Task.WaitAsync(_holdAtMost, Ct);
                }
            },
            afterReply: async (keys, reply) =>
            {
                if (Volatile.Read(ref holding) && keys.Length > 0 && leasedJobs.Contains(keys[0]))
                {
                    var flagged = RedisGenerationRead.From(((RedisResult[])reply!)[0]).Flagged;
                    if (Interlocked.Increment(ref renewed) == _renewals)
                    {
                        renewalsRan.SetResult();
                    }

                    if (await UntilAsync(() => store!.Readiness.State == RedisStoreState.Ready) && flagged)
                    {
                        Interlocked.Increment(ref crossedTheClear);
                    }
                }
            });
        store = Scope.CreateStore(hooked, loggerFactory: factory);
        store.WorkerStarting();
        var leases = await ClaimJobsAsync(store);
        leasedJobs = [.. leases.Select(l => store.Keys.Job(l.Job.Id))];
        await Scope.RemoveGenerationAsync();
        await store.ClaimJobAsync(IdleClaim(), Ct);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        var reset = await Scope.GenerationAsync();
        var pass = store.ReseedPassStarting();
        store.Reseeded(pass);
        Scope.PassTime(_leaseDuration);

        Volatile.Write(ref holding, true);
        await ReleaseTogetherAsync(store, leases);
        Volatile.Write(ref holding, false);

        crossedTheClear.Should().Be(_renewals, "every renewal read the flag before the clear and was taken in after the store became Ready");
        Named("StoreReconciled").Should().ContainSingle().Which.Value("Marker").Should().Be(reset.Marker);
        Named("StoreReconciliationJoined").Should().BeEmpty("a reply that read the flag before the clear does not join the value the clear ended");
        Named("StoreWasReset").Should().ContainSingle("only the reset before the calls");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        store.ReseedPassStarting().Should().Be(pass, "no reconciliation started again");
        (await Scope.GenerationAsync()).Should().Be(reset with { Reconciling = null });
    }

    public void Dispose() => _logs.Dispose();

    private ILoggerFactory Factory() => LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    private static JobClaim Claim() => new(_node, ["default"], ["PlainJob"], _lease);

    private static JobClaim IdleClaim() => new(_node, ["idle"], ["PlainJob"], _lease);

    private List<LogEntry> Named(string name) => [.. _logs.Entries.Where(e => e.EventId.Name == name)];

    /// <summary>Whether <paramref name="condition"/> came to hold within <see cref="_holdAtMost"/>.</summary>
    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + _holdAtMost;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(5, Ct);
        }

        return true;
    }

    /// <summary>Claims the jobs the renewals renew, leaving as many enqueued for the claims that run the claim script.</summary>
    private static async Task<List<ClaimedJob>> ClaimJobsAsync(RedisJobStore store)
    {
        for (var i = 0; i < _renewals + _claimsPerKind; i++)
        {
            await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        }

        var claimed = new List<ClaimedJob>();
        for (var i = 0; i < _renewals; i++)
        {
            claimed.Add((await store.ClaimJobAsync(Claim(), Ct))!);
        }

        claimed.Should().AllSatisfy(c => c.Should().NotBeNull()).And.HaveCount(_renewals);
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        return claimed;
    }

    /// <summary>
    /// Holds claims with jobs to take and claims without, renewals of the claimed jobs' leases and heartbeats behind one
    /// gate, then opens it: every call continues on the thread pool at once.
    /// </summary>
    private static async Task ReleaseTogetherAsync(RedisJobStore store, List<ClaimedJob> leases)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<Task>();
        void Add(Func<Task> call) => calls.Add(Task.Run(
            async () =>
            {
                await gate.Task;
                await call();
            },
            Ct));

        for (var i = 0; i < _claimsPerKind; i++)
        {
            Add(() => store.ClaimJobAsync(Claim(), Ct));
            Add(() => store.ClaimJobAsync(IdleClaim(), Ct));
        }

        foreach (var lease in leases)
        {
            Add(() => store.RenewLeaseAsync(lease.Job.Id, lease.LeaseToken, _lease, Ct));
        }

        for (var i = 0; i < _heartbeats; i++)
        {
            Add(() => store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct));
        }

        gate.SetResult();
        await Task.WhenAll(calls);
    }
}
