using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Health;

/// <summary>
/// The checks that report a running node Unhealthy, on hosts over the in-memory store with fake clocks: a stalled loop,
/// an unreachable store, a schema outside the accepted range, a worker loop that is not alive and too few live worker
/// nodes. Once the check passes again, the next run reports Degraded.
/// </summary>
public sealed class UnhealthyCheckTests
{
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-30")]
    [Trait("Req", "REQ-58")]
    public async Task ClaimsFailingThreePassesInARow_ReportUnhealthyOnEveryRun_UntilAClaimSucceeds_ThenDegraded()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddHealthCheck());
        await node.FirstHeartbeatAsync();
        await node.BecomeHealthyAsync();

        store.ClaimFailure = new IOException("connection reset");
        var claims = store.ClaimsAnsweredBy(node.Id);
        // A claim already under way may still succeed; the fifth answer means three failures in a row were counted.
        await node.RunUntilAsync(() => store.ClaimsAnsweredBy(node.Id) >= claims + 5, "the worker failed at least three claims in a row");
        var stalled = await node.CheckHealthAsync();
        var stillStalled = await node.CheckHealthAsync(2);
        store.ClaimFailure = null;
        claims = store.ClaimsAnsweredBy(node.Id);
        await node.RunUntilAsync(() => store.ClaimsAnsweredBy(node.Id) >= claims + 3, "a claim succeeded");
        var recovered = await node.CheckHealthAsync();

        stalled.Status.Should().Be(HealthStatus.Unhealthy, "the claims are stalling processing");
        stalled.Description.Should().Contain("claims failed").And.Contain("in a row").And.NotContain("connection reset");
        stillStalled.Should().Equal(HealthStatus.Unhealthy, HealthStatus.Unhealthy);
        recovered.Status.Should().Be(HealthStatus.Degraded, "an Unhealthy node recovers through Degraded");
        node.Logged("ClaimFailed").Should().NotBeEmpty("each failure is logged with its stable event id");
    }

    [Fact]
    [Trait("Req", "REQ-30")]
    public async Task OneOrTwoFailedClaims_DoNotStallProcessing()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddHealthCheck());
        await node.FirstHeartbeatAsync();
        await node.BecomeHealthyAsync();

        store.ClaimFailure = new IOException("connection reset");
        await node.RunUntilAsync(() => node.Logged("ClaimFailed").Count > 0, "a claim failed");
        store.ClaimFailure = null;
        var after = await node.CheckHealthAsync();

        after.Status.Should().Be(HealthStatus.Healthy, "one failure in a row, or two, may be a blip");
    }

    [Fact]
    [Trait("Req", "REQ-30")]
    [Trait("Req", "REQ-58")]
    public async Task PromotionFailingThreePassesInARow_ReportsUnhealthy_UntilAPromotionSucceeds()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddHealthCheck());
        await node.FirstHeartbeatAsync();
        await node.BecomeHealthyAsync();

        store.PromoteFailure = new IOException("connection reset");
        var promotions = store.PromoteCalls;
        await node.RunUntilAsync(() => store.PromoteCalls >= promotions + 5, "promotion failed at least three times in a row");
        var stalled = await node.CheckHealthAsync();
        store.PromoteFailure = null;
        promotions = store.PromoteCalls;
        await node.RunUntilAsync(() => store.PromoteCalls >= promotions + 3, "a promotion succeeded");
        var recovered = await node.CheckHealthAsync();

        stalled.Status.Should().Be(HealthStatus.Unhealthy);
        stalled.Description.Should().Contain("the promotion of due jobs failed");
        recovered.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    [Trait("Req", "REQ-30")]
    [Trait("Req", "REQ-58")]
    public async Task LeaseRecoveryFailingThreePassesInARow_ReportsUnhealthy_UntilARecoverySucceeds()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddHealthCheck());
        await node.FirstHeartbeatAsync();
        await node.BecomeHealthyAsync();

        store.RecoveryFailure = new IOException("connection reset");
        var recoveries = store.RecoverCalls;
        await node.RunUntilAsync(() => store.RecoverCalls >= recoveries + 5, "lease recovery failed at least three times in a row");
        var stalled = await node.CheckHealthAsync();
        store.RecoveryFailure = null;
        recoveries = store.RecoverCalls;
        await node.RunUntilAsync(() => store.RecoverCalls >= recoveries + 3, "a lease recovery pass succeeded");
        var recovered = await node.CheckHealthAsync();

        stalled.Status.Should().Be(HealthStatus.Unhealthy, "jobs of lost nodes stay Processing while recovery keeps failing");
        stalled.Description.Should().Contain("lease recovery failed").And.NotContain("connection reset");
        recovered.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    [Trait("Req", "REQ-31")]
    [Trait("Req", "REQ-58")]
    [Trait("Req", "NFR-51")]
    public async Task UnreachableStore_ReportsUnhealthy_WithTheFailureAttachedButNotDescribed_AndRecoversThroughDegraded()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await node.BecomeHealthyAsync();

        var failure = new IOException("Server=db;Password=hunter2 refused the connection");
        store.ClockFailure = failure;
        var unreachable = await node.CheckHealthAsync();
        var stillUnreachable = await node.CheckHealthAsync();
        node.Clock.Advance(TimeSpan.FromMinutes(1));
        await node.CheckHealthAsync();
        store.ClockFailure = null;
        var reachable = await node.CheckHealthAsync();

        unreachable.Status.Should().Be(HealthStatus.Unhealthy);
        unreachable.Exception.Should().BeSameAs(failure);
        unreachable.Description.Should().Contain("could not be reached").And.Contain(nameof(IOException)).And.NotContain("hunter2");
        stillUnreachable.Status.Should().Be(HealthStatus.Unhealthy);
        reachable.Status.Should().Be(HealthStatus.Degraded, "an Unhealthy node recovers through Degraded");
        reachable.Exception.Should().BeNull();
        node.Logged("HealthCheckStoreFailed").Select(e => (e.EventId.Id, e.Level, e.Exception)).Should().Equal(
            [(1022, LogLevel.Warning, failure), (1022, LogLevel.Warning, failure)], "the first failure, then again once a minute has passed");
        node.Logged("HealthCheckStoreStillFailing").Select(e => (e.EventId.Id, e.Level)).Should().Equal((1023, LogLevel.Debug));
    }

    [Fact]
    [Trait("Req", "REQ-31")]
    public async Task StoreThatDoesNotAnswerBeforeTheTimeout_ReportsUnhealthy_InsteadOfThrowing()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(
            store, configure: b => b.Services.AddHealthChecks().AddBellhopHealthCheck(timeout: TimeSpan.FromMilliseconds(50)));
        var hang = new TaskCompletionSource();
        await node.CheckHealthAsync();
        store.HoldClock = hang.Task;

        var run = node.CheckHealthAsync();
        await Eventually.Async(() => store.HeldClockReads > 0, "the run is waiting for the store");
        node.Clock.Advance(TimeSpan.FromMilliseconds(50));
        var hung = await run;
        store.HoldClock = null;
        var answered = await node.CheckHealthAsync();

        hung.Status.Should().Be(HealthStatus.Unhealthy);
        hung.Description.Should().Contain("did not answer within 00:00:00.0500000");
        answered.Status.Should().Be(HealthStatus.Degraded, "the timed-out run counted as a failing run, so the node recovers through Degraded");
    }

    [Fact]
    [Trait("Req", "REQ-31")]
    [Trait("Req", "REQ-35")]
    public async Task RunCancelledByItsCaller_Throws_AndDoesNotCount_SoAnAbortedProbeLeavesTheNodeHealthy()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(
            store, configure: b => b.Services.AddHealthChecks().AddBellhopHealthCheck(timeout: TimeSpan.FromMinutes(1)));
        await node.BecomeHealthyAsync();
        var service = node.Host.Services.GetRequiredService<HealthCheckService>();
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        store.HoldClock = new TaskCompletionSource().Task;

        var aborted = service.CheckHealthAsync(probe.Token);
        await Eventually.Async(() => store.HeldClockReads > 0, "the run is waiting for the store");
        await probe.CancelAsync();
        await FluentActions.Awaiting(() => aborted).Should().ThrowAsync<OperationCanceledException>();
        store.HoldClock = null;
        var next = await node.CheckHealthAsync();

        next.Status.Should().Be(HealthStatus.Healthy, "a run its caller cancelled says nothing about the store");
        node.Logged("HealthCheckStoreFailed").Should().BeEmpty("the store did not fail");
        node.Logged("NodeHealthWorsened").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-31")]
    [Trait("Req", "REQ-35")]
    public async Task SlowRun_ThatFailsAfterALaterRunHasPassed_ChangesNothing_AndReportsTheLaterResult()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await node.BecomeHealthyAsync();
        var hang = new TaskCompletionSource();
        store.HoldClock = hang.Task;

        var slow = node.CheckHealthAsync();
        await Eventually.Async(() => store.HeldClockReads > 0, "the slow run is waiting for the store");
        store.HoldClock = null;
        var later = await node.CheckHealthAsync();
        hang.SetException(new IOException("connection reset"));
        var overtaken = await slow;
        var next = await node.CheckHealthAsync();

        later.Status.Should().Be(HealthStatus.Healthy);
        overtaken.Status.Should().Be(HealthStatus.Healthy, "a run that a later-started run overtook reports the later result");
        overtaken.Description.Should().Be(later.Description);
        next.Status.Should().Be(HealthStatus.Healthy, "the overtaken run's failure is older than the later run's pass, so it did not count");
        node.Logged("NodeHealthWorsened").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-32")]
    [Trait("Req", "REQ-58")]
    public async Task SlowRun_ThatPassesAfterALaterRunHasFailed_ChangesNothing_AndReportsTheLaterResult()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await node.BecomeHealthyAsync();
        var hang = new TaskCompletionSource();
        store.HoldClock = hang.Task;

        var slow = node.CheckHealthAsync();
        await Eventually.Async(() => store.HeldClockReads > 0, "the slow run is waiting for the store");
        store.HoldClock = null;
        store.Schema = new StoreSchema(3, 1);
        var later = await node.CheckHealthAsync();
        store.Schema = null;
        hang.SetResult();
        var overtaken = await slow;
        var next = await node.CheckHealthAsync();

        later.Status.Should().Be(HealthStatus.Unhealthy);
        overtaken.Status.Should().Be(HealthStatus.Unhealthy, "a pass that started before a counted failure is older than it");
        next.Status.Should().Be(HealthStatus.Degraded, "the first pass after the failure takes the node to Degraded");
    }

    [Theory]
    [Trait("Req", "REQ-32")]
    [InlineData(1, 1, true)]
    [InlineData(2, 3, true)]
    [InlineData(4, 3, false)]
    [InlineData(1, 3, false)]
    [InlineData(0, 1, false)]
    public async Task StoredSchema_PassesOnlyAtTheExpectedVersionOrOneOlder(int stored, int expected, bool passes)
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());
        await node.BecomeHealthyAsync();

        store.Schema = new StoreSchema(stored, expected);
        var entry = await node.CheckHealthAsync();

        entry.Status.Should().Be(passes ? HealthStatus.Healthy : HealthStatus.Unhealthy);
        if (!passes)
        {
            entry.Description.Should().Contain($"schema is version {stored}");
        }
    }

    [Fact]
    [Trait("Req", "REQ-32")]
    [Trait("Req", "REQ-58")]
    public async Task NewerSchema_FromANodeOnTheNextVersion_ReportsUnhealthy_WhileTheWorkerKeepsWorking()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddHealthCheck());
        await node.FirstHeartbeatAsync();
        await node.BecomeHealthyAsync();

        store.Schema = new StoreSchema(2, 1);
        var newer = await node.CheckHealthAsync();
        var id = (await node.Client.EnqueueAsync(new PlainJob("a@example.com", 1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.Succeeded, "the worker ran the job on the newer schema");
        var stillNewer = await node.CheckHealthAsync();
        store.Schema = null;
        var replaced = await node.CheckHealthAsync();

        newer.Status.Should().Be(HealthStatus.Unhealthy);
        stillNewer.Status.Should().Be(HealthStatus.Unhealthy);
        node.Host.WorkerIsRunning().Should().BeTrue("the health check only reports; migrations are additive");
        replaced.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    [Trait("Req", "REQ-33")]
    public async Task WorkerLoopsThatFaulted_ReportUnhealthy()
    {
        var clock = new FaultingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock, configure: b => b.AddHealthCheck());
        try
        {
            await node.FirstHeartbeatAsync();
            await node.BecomeHealthyAsync();

            clock.TimerFailure = new InvalidOperationException("the timer queue is broken");
            await node.RunUntilAsync(
                () => node.CheckHealthAsync().GetAwaiter().GetResult().Status == HealthStatus.Unhealthy,
                "a loop ran a pass and then failed to wait for the next",
                node.HeartbeatInterval);
            var faulted = await node.CheckHealthAsync();

            faulted.Status.Should().Be(HealthStatus.Unhealthy);
            faulted.Description.Should().Contain("the worker's loops are not running");
        }
        finally
        {
            clock.TimerFailure = null;
            try
            {
                await node.DisposeAsync();
            }
            catch (InvalidOperationException stopFailure) when (stopFailure.Message == "the timer queue is broken")
            {
                // Stopping the worker rethrows the fault this test gave its loops.
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-33")]
    [Trait("Req", "REQ-44")]
    public async Task ClientOnlyNode_NeverFailsTheWorkerChecks_HoweverManyWorkerNodesAreRequired()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var web = await JobNode.StartAsync(
            store, configure: b => b.AddHealthCheck(), configuration: new Dictionary<string, string?> { ["Bellhop:MinNodesAlive"] = "1000" });

        var statuses = await web.CheckHealthAsync(3);

        statuses.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy);
    }

    [Fact]
    [Trait("Req", "REQ-44")]
    [Trait("Req", "REQ-49")]
    [Trait("Req", "REQ-58")]
    public async Task FewerLiveWorkerNodesThanMinNodesAlive_ReportEveryWorkerNodeUnhealthy_UntilEnoughSendHeartbeats()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        var three = new Dictionary<string, string?> { ["Bellhop:MinNodesAlive"] = "3" };
        await using var a = await JobNode.StartAsync(store, worker: true, claims: false, configure: x => x.AddHealthCheck(), configuration: three);
        await using var b = await JobNode.StartAsync(store, worker: true, claims: false, configure: x => x.AddHealthCheck(), configuration: three);
        await using var web = await JobNode.StartAsync(store, configure: x => x.AddHealthCheck(), configuration: three);
        await Eventually.Async(() => store.Inner.GetNodesAsync(Ct).GetAwaiter().GetResult().Count == 2, "both worker nodes sent a heartbeat");

        var twoOfThree = (await a.CheckHealthAsync(), await b.CheckHealthAsync());
        var webWithTwo = await web.CheckHealthAsync();
        var c = await JobNode.StartAsync(store, worker: true, claims: false, configure: x => x.AddHealthCheck(), configuration: three);
        await Eventually.Async(() => store.Inner.GetNodesAsync(Ct).GetAwaiter().GetResult().Count == 3, "the third worker node sent a heartbeat");
        var threeOfThree = (await a.CheckHealthAsync(), await b.CheckHealthAsync(), await c.CheckHealthAsync());

        await c.DisposeAsync();
        storeClock.Now += TimeSpan.FromMinutes(5);
        await JobNode.RunHeartbeatsAsync([a, b]);
        var cLost = (await a.CheckHealthAsync(), await b.CheckHealthAsync());

        (twoOfThree.Item1.Status, twoOfThree.Item2.Status).Should().Be((HealthStatus.Unhealthy, HealthStatus.Unhealthy));
        twoOfThree.Item1.Description.Should().Contain("2 worker nodes have sent a heartbeat within 00:05:00").And.Contain("MinNodesAlive (3)");
        webWithTwo.Status.Should().Be(HealthStatus.Degraded, "a client-only node neither checks nor counts the worker nodes");
        (threeOfThree.Item1.Status, threeOfThree.Item2.Status, threeOfThree.Item3.Status)
            .Should().Be((HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Degraded));
        (cLost.Item1.Status, cLost.Item2.Status).Should().Be(
            (HealthStatus.Unhealthy, HealthStatus.Unhealthy), "c's last heartbeat is NodeLostAfter old, so only two worker nodes are alive");
    }

    [Fact]
    [Trait("Req", "REQ-44")]
    [Trait("Req", "REQ-49")]
    [Trait("Req", "REQ-60")]
    public async Task WorkerNodeWhoseLastHeartbeatIsJustUnderNodeLostAfterOld_StillCounts()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        var two = new Dictionary<string, string?> { ["Bellhop:MinNodesAlive"] = "2" };
        await using var a = await JobNode.StartAsync(store, worker: true, claims: false, configure: x => x.AddHealthCheck(), configuration: two);
        var b = await JobNode.StartAsync(store, worker: true, claims: false, configuration: two);
        await Eventually.Async(() => store.Inner.GetNodesAsync(Ct).GetAwaiter().GetResult().Count == 2, "both worker nodes sent a heartbeat");
        await b.DisposeAsync();
        var lastHeartbeat = storeClock.Now;

        storeClock.Now = lastHeartbeat + TimeSpan.FromMinutes(5) - _tick;
        await a.RunHeartbeatsAsync();
        var justAlive = await a.CheckHealthAsync();
        storeClock.Now = lastHeartbeat + TimeSpan.FromMinutes(5);
        await a.RunHeartbeatsAsync();
        var lost = await a.CheckHealthAsync();

        justAlive.Status.Should().Be(HealthStatus.Degraded);
        lost.Status.Should().Be(HealthStatus.Unhealthy);
    }
}
