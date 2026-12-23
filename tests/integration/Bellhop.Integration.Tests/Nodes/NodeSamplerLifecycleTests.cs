using Bellhop.Hosting;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.Execution;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// Which nodes sample themselves: every running node, whatever it registers, and no node that is still starting,
/// failed to start, is draining or has stopped.
/// </summary>
public sealed class NodeSamplerLifecycleTests
{
    private static readonly TimeSpan _interval = NodeSamplerTests.DefaultInterval;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task ClientOnlyWorkerAndBareNodesOnOneStore_EachWriteTheirOwnSamples()
    {
        var store = NodeSamplerTests.NewStore();
        await using var client = await JobNode.StartAsync(store, recordTimers: true);
        await using var worker = await JobNode.StartAsync(store, worker: true, claims: false, recordTimers: true);
        await using var bare = await JobNode.StartAsync(store, client: false, recordTimers: true);
        JobNode[] nodes = [client, worker, bare];

        foreach (var node in nodes)
        {
            await NodeSampling.RunIntervalsAsync(node, 2);
        }

        var stored = await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct);
        foreach (var node in nodes)
        {
            stored.Where(s => s.Node == node.Id).Select(s => s.TakenAt)
                .Should().Equal([JobNode.Start + _interval, JobNode.Start + (2 * _interval)], "node {0} samples itself", node.Id);
            node.Store.SamplesSent.Should().HaveCount(2).And.OnlyContain(s => s.Node == node.Id, "a node writes only samples of itself");
        }

        stored.Should().HaveCount(6);
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task ANodeStillStartingOnAnUnreachableStore_WritesNoSample_AndItsFirstComesOneIntervalAfterItRuns()
    {
        var store = NodeSamplerTests.NewStore();
        var observed = new ObservedStore(store) { SchemaFailure = new IOException("The database did not answer.") };
        await using var node = await JobNode.StartAsync(observed, recordTimers: true);

        // Retries after 1, 2, 4, 8 and 16 s, 31 s in all, more than two intervals; the store answers the last.
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var wait = BellhopHostedService.RetryDelay(attempt);
            await Eventually.Async(() => node.Timers!.StartsOf(wait).Count == 1, $"the node waits {wait} before trying again");
            node.Host.Node().State.Should().Be(NodeState.Starting);
            observed.SampleWrites.Should().Be(0, "a node that is still starting samples nothing");
            if (attempt == 5)
            {
                observed.SchemaFailure = null;
            }

            node.Clock.Advance(wait);
        }

        await Eventually.Async(() => node.Logged("NodeRunning").Count == 1, "the node runs");
        var runningAt = node.Clock.GetUtcNow();
        runningAt.Should().Be(JobNode.Start + TimeSpan.FromSeconds(31));
        observed.SampleWrites.Should().Be(0);

        await NodeSampling.RunIntervalsAsync(node, 2);

        (await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct)).Select(s => s.TakenAt)
            .Should().Equal(runningAt + _interval, runningAt + (2 * _interval));
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task ANodeThatFailedToStart_WritesNoSample_HoweverFarItsClockMoves()
    {
        var observed = new ObservedStore(NodeSamplerTests.NewStore()) { Schema = new StoreSchema(2, 1) };
        await using var node = JobNode.Create(observed, recordTimers: true);
        await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();
        node.Host.Node().State.Should().Be(NodeState.StartupFailed);

        await AdvanceIntervalsAsync(node, 8);

        observed.SampleWrites.Should().Be(0);
        node.Timers!.StartsOf(_interval).Should().BeEmpty("sampling never started");
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task AStoppedNode_WritesNoSample_HoweverFarItsClockMoves()
    {
        var store = NodeSamplerTests.NewStore();
        await using var node = await JobNode.StartAsync(store, recordTimers: true);
        await NodeSampling.RunIntervalsAsync(node, 2);

        await node.Host.StopAsync(Ct);
        node.Host.Node().State.Should().Be(NodeState.Stopped);
        await AdvanceIntervalsAsync(node, 8);

        node.Store.SampleWrites.Should().Be(2, "nothing was written once the node stopped, nor by the stop itself");
        (await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct)).Should().HaveCount(2);
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task ANodeDrainingItsJobs_WritesNoSample_WhileItWaitsForThem()
    {
        var store = NodeSamplerTests.NewStore();
        await store.CreateJobAsync(new NewJob("WaitJob", """{"Number":1,"Throw":false}""", "default", timeout: TimeSpan.FromDays(30)), "client", Ct);
        var gate = new WaitGate();
        await using var node = JobNode.Create(
            store, worker: true, recordTimers: true, configure: b => b.AddWaitJobs(gate), configuration: ShutdownTesting.ShutdownTimeout(300));
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => gate.Running == 1, "the node runs the job");
        await NodeSampling.RunIntervalsAsync(node, 1);

        var (stop, _) = await node.BeginStopAsync();
        await AdvanceIntervalsAsync(node, 8);

        node.Host.Node().State.Should().Be(NodeState.Draining, "the job still runs, and 2 minutes is within the 5-minute ShutdownTimeout");
        node.Store.SampleWrites.Should().Be(1, "a draining node samples nothing");
        gate.ReleaseAll();
        await stop.StoppedAsync();
        node.Store.SampleWrites.Should().Be(1);
    }

    /// <summary>Moves the node's clock on by a whole interval at a time, letting its background work run after each.</summary>
    private static async Task AdvanceIntervalsAsync(JobNode node, int count)
    {
        for (var i = 0; i < count; i++)
        {
            node.Clock.Advance(_interval);
            await Task.Delay(5, Ct);
        }
    }
}
