using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// Hosts that stop the node twice, or dispose it before or while it stops, as a minimal-hosting application run by
/// WebApplicationFactory does: its own Run stops the host beside the factory's stop, and whichever returns first
/// disposes the services. The node stops as it would after one stop, and nothing throws.
/// </summary>
public sealed class ShutdownOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    public async Task SecondStop_WhileTheFirstDrains_WaitsForIt_AndTheJobStillGetsItsShutdownTimeoutAndIsHandedBack()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var shutdownTimeout = node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout;

            var (first, stoppedAt) = await node.BeginStopAsync();
            var second = node.Host.Node().StopAsync(Ct);
            await node.AdvanceToAsync(stoppedAt + shutdownTimeout - TimeSpan.FromMilliseconds(1));
            await TimeoutTesting.SettleAsync();

            second.IsCompleted.Should().BeFalse("a second stop waits for the drain the first one runs");
            first.IsCompleted.Should().BeFalse("the job still has time");
            (node.Host.Node().State, store.Inner.Job(id).State).Should().Be((NodeState.Draining, JobState.Processing));
            log.Run(1).Token.IsCancellationRequested.Should().BeFalse();

            node.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await first.StoppedAsync();
            await second.StoppedAsync();

            node.Host.Node().State.Should().Be(NodeState.Stopped);
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue("ShutdownTimeout has passed");
            var handedBack = store.Inner.Job(id);
            (handedBack.State, handedBack.Attempt, handedBack.LeaseOwner).Should().Be((JobState.Enqueued, 0, (string?)null));
            store.ReleaseCalls.Should().Be(1);
            (node.Logged("NodeStopping").Count, node.Logged("NodeDraining").Count, node.Logged("NodeStopped").Count)
                .Should().Be((1, 1, 1), "the node stopped once");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-140")]
    public async Task SecondStopWhoseHostStopsWaiting_EndsOnlyItsOwnWait_AndTheFirstStillDrains()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var shutdownTimeout = node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout;
            var (first, stoppedAt) = await node.BeginStopAsync();
            using var givenUp = new CancellationTokenSource();
            await givenUp.CancelAsync();

            var second = () => node.Host.Node().StopAsync(givenUp.Token);

            await second.Should().ThrowAsync<OperationCanceledException>("its own host stopped waiting");
            first.IsCompleted.Should().BeFalse("the first stop still gives the job its ShutdownTimeout");
            log.Run(1).Token.IsCancellationRequested.Should().BeFalse();
            await node.AdvanceToAsync(stoppedAt + shutdownTimeout);
            await first.StoppedAsync();
            node.Host.Node().State.Should().Be(NodeState.Stopped);
            store.Inner.Job(id).State.Should().Be(JobState.Enqueued, "the first stop handed the job back");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task HostThatDisposesTheNodeWhileItStops_StopsItWithoutThrowing_AndClaimingStillStopsBeforeDraining()
    {
        var log = new TimeoutLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = ShutdownTesting.CreateWorker(store, log);
        var service = node.Host.Node();
        var states = new ConcurrentQueue<NodeState>();
        store.OnClaim = _ => states.Enqueue(service.State);
        var answer = new TaskCompletionSource();
        store.HoldClaim = answer.Task;
        Task? stop = null;
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => store.HeldClaims == 1, "the claim loop sent a claim");

            // The stop waits for the claim's answer, so the worker's duties are not stopped yet when the host disposes them.
            stop = Task.Run(() => node.Host.StopAsync(Ct), Ct);
            await Eventually.Async(() => node.Logged("NodeStopping").Count == 1, "the stop began");
            node.Host.Dispose();
            answer.SetResult();

            await stop.StoppedAsync();

            service.State.Should().Be(NodeState.Stopped);
            states.Should().OnlyContain(state => state == NodeState.Running, "claiming stopped before the node was Draining");
            node.Logged("NodeDraining").Should().ContainSingle();
            node.Logged("NodeStopped").Should().ContainSingle();
        }
        finally
        {
            answer.TrySetResult();
            log.ReleaseAll();
            if (stop is not null)
            {
                await Task.WhenAny(stop);
            }

            node.Host.Dispose();
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task StopThatFoundTheNodeNotYetRunning_LeavesALaterStopToStopIt_OnceItRuns()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = JobNode.Create(store, worker: true);

        await node.Host.Node().StopAsync(Ct);
        await node.Host.StartAsync(Ct);
        await node.Host.StopAsync(Ct);

        node.Host.Node().State.Should().Be(NodeState.Stopped, "the stop that came before the start had nothing to stop");
        node.Host.WorkerIsRunning().Should().BeFalse();
        node.Logged("NodeStopped").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task HostThatDisposesARunningNodeBeforeItStops_StillStopsIt_WithoutThrowing()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = JobNode.Create(store, worker: true);
        var service = node.Host.Node();
        try
        {
            await node.Host.StartAsync(Ct);
            await node.RunUntilAsync(() => store.ClaimCalls >= 1, "the worker claimed");

            node.Host.Dispose();
            var stop = () => service.StopAsync(Ct);

            await stop.Should().NotThrowAsync();
            service.State.Should().Be(NodeState.Stopped);
            node.Logged("NodeStopped").Should().ContainSingle();
        }
        finally
        {
            node.Host.Dispose();
        }
    }

    [Fact]
    [Trait("Req", "REQ-55")]
    public async Task HostThatDisposesANodeStillStartingBeforeItStops_StillStopsIt_AndTheNodeTriesTheStoreNoMore()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            SchemaFailure = new IOException("The database did not answer."),
        };
        var node = JobNode.Create(store, worker: true, nodeClock: clock);
        var service = node.Host.Node();
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => !clock.Waits.IsEmpty, "the node waits before its next attempt");

            node.Host.Dispose();
            var stop = () => service.StopAsync(Ct);

            await stop.Should().NotThrowAsync();
            var reads = store.SchemaReads;
            store.SchemaFailure = null;
            clock.Advance(TimeSpan.FromMinutes(1));
            await TimeoutTesting.SettleAsync();
            service.State.Should().Be(NodeState.Stopped);
            store.SchemaReads.Should().Be(reads, "no attempt to reach the store is made after the stop");
            (store.ClaimCalls, store.HeartbeatCalls).Should().Be((0, 0), "the worker never started");
        }
        finally
        {
            node.Host.Dispose();
        }
    }
}
