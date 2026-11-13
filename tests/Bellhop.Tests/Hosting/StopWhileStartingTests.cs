using Bellhop.Hosting;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A host stop that comes while the node is still starting, waiting out a store outage or holding the migration lock:
/// the node stops retrying, releases the lock, and is Stopped without ever starting its worker or a background duty.
/// </summary>
public sealed class StopWhileStartingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-55")]
    [Trait("Req", "REQ-25")]
    public async Task HostStopsWhileTheStoreIsUnreachable_TheNodeTriesNoMore_IsStopped_AndNeverRunsOnceTheStoreAnswers()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = Unreachable();
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
        await Eventually.Async(() => !clock.Waits.IsEmpty, "the node waits before its next attempt");
        var reads = store.SchemaReads;

        await node.Host.StopAsync(Ct);
        store.SchemaFailure = null;
        for (var i = 0; i < 10; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(2, Ct);
        }

        node.Host.Node().State.Should().Be(NodeState.Stopped);
        node.Host.WorkerIsRunning().Should().BeFalse();
        store.SchemaReads.Should().Be(reads, "no attempt to reach the store is made after the stop");
        (store.ClaimCalls, store.HeartbeatCalls, store.PromoteCalls, store.RecoverCalls, store.SweepCalls)
            .Should().Be((0, 0, 0, 0, 0), "no worker loop and no background duty ever started");
        var stopped = node.Logged("NodeStoppedWhileStarting").Should().ContainSingle().Subject;
        (stopped.EventId.Id, stopped.Level).Should().Be((1028, LogLevel.Information));
        node.Logged("NodeRunning").Should().BeEmpty();
        node.Logged("NodeDraining").Should().BeEmpty();
        node.Logged("NodeStartFailed").Should().BeEmpty("a stop is not a failed start");
    }

    [Fact]
    [Trait("Req", "REQ-55")]
    [Trait("Req", "REQ-56")]
    public async Task HostStopsWhileItsStartHoldsTheMigrationLock_TheNodeReleasesTheLock_AndIsStopped()
    {
        using var schema = new SharedSchema(1, 2);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        schema.BeforeApply = (_, _, ct) =>
        {
            holding.TrySetResult();
            return never.Task.WaitAsync(ct);
        };
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { SharedSchema = schema };
        await using var node = JobNode.Create(store, worker: true);
        schema.StateOf = _ => node.Host.Node().State;
        var start = node.Host.StartAsync(Ct);
        await holding.Task.WaitAsync(Ct);
        schema.Holder.Should().Be(store, "the node holds the lock while it migrates");

        node.Host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await FluentActions.Awaiting(() => start).Should().ThrowAsync<OperationCanceledException>();
        await node.Host.StopAsync(Ct);

        node.Host.Node().State.Should().Be(NodeState.Stopped, "the application stopping is a stop of a starting node, not a failed start");
        node.Host.WorkerIsRunning().Should().BeFalse();
        schema.Holder.Should().BeNull("the lock was released");
        (schema.Applied.Count, schema.StoredVersion).Should().Be((0, 1), "nothing was applied");
        schema.Violations.Should().BeEmpty("the node released the lock while it was still Starting");
        node.Logged("NodeStoppedWhileStarting").Should().ContainSingle();
        node.Logged("NodeStartFailed").Should().BeEmpty();
        store.ClaimCalls.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-55")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-25")]
    public async Task HostStopsWhileANodeThatRetriedTheStoreHoldsTheMigrationLock_TheNodeReleasesTheLock_AndIsStopped()
    {
        using var schema = new SharedSchema(1, 2);
        var never = new TaskCompletionSource();
        schema.BeforeApply = (_, _, ct) => never.Task.WaitAsync(ct);
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            SharedSchema = schema,
            SchemaFailure = new IOException("The database did not answer."),
        };
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
        schema.StateOf = _ => node.Host.Node().State;
        store.SchemaFailure = null;
        await node.RunUntilAsync(() => schema.Holder == store, "the node reached the store and holds the lock", TimeSpan.FromSeconds(1));

        await node.Host.StopAsync(Ct);

        node.Host.Node().State.Should().Be(NodeState.Stopped);
        node.Host.WorkerIsRunning().Should().BeFalse();
        schema.Holder.Should().BeNull();
        schema.Applied.Should().BeEmpty();
        schema.Violations.Should().BeEmpty();
        node.Logged("NodeStoppedWhileStarting").Should().ContainSingle();
        node.Logged("NodeRunning").Should().BeEmpty();
        store.ClaimCalls.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-55")]
    [Trait("Req", "REQ-56")]
    public async Task StartCancelledByItsCaller_NotByTheApplicationStopping_IsStillAFailedStart()
    {
        using var schema = new SharedSchema(1, 2);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        schema.BeforeApply = (_, _, ct) =>
        {
            holding.TrySetResult();
            return never.Task.WaitAsync(ct);
        };
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { SharedSchema = schema };
        await using var node = JobNode.Create(store, worker: true);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var start = node.Host.StartAsync(caller.Token);
        await holding.Task.WaitAsync(Ct);

        await caller.CancelAsync();
        await FluentActions.Awaiting(() => start).Should().ThrowAsync<OperationCanceledException>();

        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        node.Logged("NodeStoppedWhileStarting").Should().BeEmpty();
        schema.Holder.Should().BeNull();
        node.Host.WorkerIsRunning().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-55")]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-18")]
    public async Task Property_HostStopRacingTheStart_StopsTheNodeBeforeItRuns_OrDrainsItAfter_AndNothingRunsOnceItHasStopped()
    {
        await RandomCases.ForAllAsync(12, async random =>
        {
            var clock = new WaitRecordingClock(JobNode.Start);
            var store = Unreachable();
            await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
            await Eventually.Async(() => !clock.Waits.IsEmpty, "the node waits before its next attempt");
            store.SchemaFailure = null;

            // The wait ends on another thread, and the rest of the start runs there while the host stops.
            var retry = Task.Run(() => clock.Advance(clock.Waits.First()), Ct);
            await Task.Delay(random.Next(0, 3), Ct);
            await node.Host.StopAsync(Ct);
            await retry;

            var ran = node.Logged("NodeRunning").Count == 1;
            node.Host.Node().State.Should().Be(NodeState.Stopped);
            node.Host.WorkerIsRunning().Should().BeFalse();
            if (ran)
            {
                node.Logged("NodeDraining").Should().ContainSingle("a node that ran drains under REQ-27");
                node.Logged("NodeStoppedWhileStarting").Should().BeEmpty();
            }
            else
            {
                node.Logged("NodeStoppedWhileStarting").Should().ContainSingle();
                node.Logged("NodeDraining").Should().BeEmpty();
                (store.ClaimCalls, store.HeartbeatCalls, store.PromoteCalls, store.RecoverCalls)
                    .Should().Be((0, 0, 0, 0), "a node stopped before it ran started no worker and no duty");
            }

            var calls = (store.ClaimCalls, store.HeartbeatCalls, store.PromoteCalls, store.RecoverCalls, store.SweepCalls, store.SchemaReads);
            for (var i = 0; i < 10; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(30));
                await Task.Delay(2, Ct);
            }

            (store.ClaimCalls, store.HeartbeatCalls, store.PromoteCalls, store.RecoverCalls, store.SweepCalls, store.SchemaReads)
                .Should().Be(calls, "nothing runs once the node has stopped");
        });
    }

    private static ObservedStore Unreachable() =>
        new(new InMemoryJobStore(new ManualClock(JobNode.Start))) { SchemaFailure = new IOException("The database did not answer.") };
}
