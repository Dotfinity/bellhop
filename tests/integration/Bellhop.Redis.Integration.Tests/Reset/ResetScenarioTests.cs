using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The scenarios of a reset: a new server initialised by the first worker, without a report, and claims allowed once
/// its reconciliation ends; a restore from an older copy reported by the worker that saw a later value; and a client-only
/// node that saw the marker, which never starts a reconciliation when the marker goes. The node's clock is a fake the
/// test moves to drive its loops; the reconciliation's wait, three seconds of LeaseDuration, passes in real time on the
/// server's clock.
/// </summary>
public sealed class ResetScenarioTests(RedisServer server) : RedisTest(server)
{
    private static readonly TimeSpan _step = TimeSpan.FromMilliseconds(200);

    [Fact]
    [Trait("Req", "SCN-503")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-500")]
    public async Task Scn503_ANewRedisServerIsInitialised_NotReportedAsAReset()
    {
        await Scope.RemoveGenerationAsync();
        await using var host = RedisHost.Create(
            b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = "00:00:03" });
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;

        // The hash as the read that first saw it found it, before the reconciliation could end and an advance follow.
        GenerationHash? first = null;
        await DriveUntilAsync(
            host,
            async () => (first = await Scope.GenerationAsync()) is { IsMissing: false },
            "the worker wrote the first marker");
        var id = (await host.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), ct: Ct)).JobId;
        var flaggedWhileEnqueued = 0;
        await DriveUntilAsync(
            host,
            async () =>
            {
                var state = (await store.GetJobAsync(id, Ct))!.State;
                var marker = await Scope.GenerationAsync();
                if (state == JobState.Enqueued)
                {
                    flaggedWhileEnqueued += marker.IsFlagged ? 1 : 0;
                }
                else
                {
                    marker.IsFlagged.Should().BeFalse("a job is claimed only once the flag is cleared");
                }

                return state == JobState.Succeeded;
            },
            "the job ran after the reconciliation");

        (first!.Marker, first.Reconciling).Should().Be((0L, 0L), "the first marker has the lowest value, flagged as reconciling");
        first.LastReset.Should().BePositive("its last reset is the server's time");
        flaggedWhileEnqueued.Should().BePositive("the job waited while the first marker was flagged");
        var last = await Scope.GenerationAsync();
        last.IsMissing.Should().BeFalse();
        last.IsFlagged.Should().BeFalse("the reconciliation cleared the flag");
        last.LastReset.Should().Be(first.LastReset, "the first Ready worker may advance the lowest value at once, but leaves the last reset");
        var initialised = host.Logged("StoreInitialised").Should().ContainSingle().Which;
        initialised.Level.Should().Be(LogLevel.Information);
        host.Logged("StoreWasReset").Should().BeEmpty("a new server is no reset");
        host.Logs.Entries.Where(e => e.Level >= LogLevel.Error).Should().BeEmpty();
        host.Logged("StoreReconciled").Should().ContainSingle();
        (await Scope.KeysAsync()).Should().NotContain(k => k.EndsWith(":reset", StringComparison.Ordinal), "no reset is recorded as unacknowledged");
        store.Readiness.State.Should().Be(RedisStoreState.Ready, "claims are allowed");
    }

    [Fact]
    [Trait("Req", "SCN-505")]
    [Trait("Req", "REQ-507")]
    public async Task Scn505_ARestoreFromAnOlderSnapshotIsDetected()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var n1 = Scope.CreateStore(loggerFactory: factory);
        n1.WorkerStarting();
        await Scope.WriteGenerationAsync(7, null, 7);
        await IdleClaimAsync(n1);
        n1.Generation.LastSeen.Should().Be(7);
        await Scope.WriteGenerationAsync(5, null, 5);

        await IdleClaimAsync(n1);

        logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle().Which.Value("LastSeen").Should().Be(7L);
        var marker = await Scope.GenerationAsync();
        marker.Marker.Should().BeGreaterThan(7);
        marker.IsFlagged.Should().BeTrue();
        n1.Readiness.State.Should().Be(RedisStoreState.Reconciling, "n1 is re-seeding");
    }

    [Fact]
    [Trait("Req", "SCN-506")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-526")]
    public async Task Scn506_AClientOnlyNodeDoesNotStartAReconciliation()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var seenJob = (await host.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), ct: Ct)).JobId;
        (await store.ClaimJobByIdAsync(seenJob, "n2", TimeSpan.FromMinutes(5), Ct)).Claimed.Should().NotBeNull();
        store.Generation.LastSeen.Should().NotBeNull("n2 has seen the generation marker");

        await Scope.FlushAsync();
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            var enqueued = (await host.Client.EnqueueAsync(new PlainJob("bob@example.com", 2), ct: Ct)).JobId;
            (await store.ClaimJobByIdAsync(enqueued, "n2", TimeSpan.FromMinutes(5), Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls);
            (await store.ClaimJobAsync(new JobClaim("n2", ["default"], ["PlainJob"], TimeSpan.FromMinutes(5)), Ct)).Should().BeNull();
            for (var i = 0; i < 10; i++)
            {
                host.Clock.Advance(TimeSpan.FromMinutes(1));
                await Task.Delay(20, Ct);
            }
        });

        var generation = Scope.GenerationKey().ToString();
        lines.Where(l => l.Line.IsLua && l.Line.Arguments.Count > 1 && l.Line.Arguments[1] == generation && l.Line.Command != "HMGET")
            .Should().BeEmpty("the impossible step never happens: n2 writes no marker");
        (await Scope.GenerationAsync()).IsMissing.Should().BeTrue();
        host.Logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318).Should().BeEmpty();
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        store.Generation.IsWorker.Should().BeFalse();
    }

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim("n1", ["idle"], ["PlainJob"], TimeSpan.FromMinutes(5)), TestContext.Current.CancellationToken);

    /// <summary>Moves the host's clock on a step at a time, letting real time pass between steps, until the condition holds.</summary>
    private static Task DriveUntilAsync(RedisHost host, Func<Task<bool>> done, string what) =>
        Polling.UntilAsync(
            async () =>
            {
                if (await done())
                {
                    return true;
                }

                host.Clock.Advance(_step);
                await Task.Delay(20, TestContext.Current.CancellationToken);
                return false;
            },
            what);
}
