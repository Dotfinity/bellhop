using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Bellhop.Tests.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A running worker node that the host stops: it stops claiming, becomes Draining, gives its jobs ShutdownTimeout to
/// finish, and stops once they have, or once ShutdownTimeout has passed and those still running were handed back.
/// Worker hosts over the in-memory store, with fake clocks the tests move to the tick.
/// </summary>
public sealed class GracefulShutdownTests
{
    private static readonly TimeSpan _oneMillisecond = TimeSpan.FromMilliseconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-17")]
    [InlineData(null, null, 30)]
    [InlineData(5, null, 5)]
    [InlineData(null, 5, 5)]
    [InlineData(20, 5, 5)]
    public async Task HandlerIgnoringItsToken_IsSignalledForTheShutdown_OnlyOnceShutdownTimeoutHasPassedSinceTheStop(int? configured, int? inCode, int seconds)
    {
        var shutdownTimeout = TimeSpan.FromSeconds(seconds);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(
            store,
            log,
            storeClock,
            b =>
            {
                if (inCode is { } code)
                {
                    b.Configure(o => o.ShutdownTimeout = TimeSpan.FromSeconds(code));
                }
            },
            configured is { } value ? ShutdownTesting.ShutdownTimeout(value) : null);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var run = log.Run(1);

            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + shutdownTimeout - _oneMillisecond);
            await TimeoutTesting.SettleAsync();

            run.Token.IsCancellationRequested.Should().BeFalse($"less than {shutdownTimeout} has passed since the stop");
            stop.IsCompleted.Should().BeFalse("the node waits for its running job");
            (node.Host.Node().State, store.Inner.Job(id).State).Should().Be((NodeState.Draining, JobState.Processing));
            node.Logged("ShutdownTimeoutPassed").Should().BeEmpty();

            node.Clock.Advance(_oneMillisecond);
            await stop.StoppedAsync();

            run.Token.IsCancellationRequested.Should().BeTrue($"{shutdownTimeout} has passed since the stop");
            node.Clock.GetUtcNow().Should().Be(stoppedAt + shutdownTimeout);
            node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout.Should().Be(shutdownTimeout);
            node.Host.Node().State.Should().Be(NodeState.Stopped);
            run.HasEnded.Should().BeFalse("the node stops without waiting for a handler that ignores its token");
            var passed = node.Logged("ShutdownTimeoutPassed").Should().ContainSingle().Subject;
            (passed.EventId.Id, passed.Level, passed.Value("Count"), passed.Value("ShutdownTimeout"))
                .Should().Be((2094, LogLevel.Warning, (object?)1, (object?)shutdownTimeout));
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-127")]
    public async Task HandlerReturningWithinShutdownTimeout_Succeeds_AndTheNodeStopsAtOnce_WithItsTokenNeverSignalled()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(10));

            log.Run(1).Release();
            await stop.StoppedAsync();

            node.Clock.GetUtcNow().Should().Be(stoppedAt + TimeSpan.FromSeconds(10), "the node stopped once its last job finished");
            node.Host.Node().State.Should().Be(NodeState.Stopped);
            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((JobState.Succeeded, 1));
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Succeeded);
            log.Run(1).Token.IsCancellationRequested.Should().BeFalse("a job that finished in time is never cancelled for the shutdown");
            store.ReleaseCalls.Should().Be(0);
            node.Logged("ShutdownTimeoutPassed").Should().BeEmpty();
            node.Logged("JobReleasedAtShutdown").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-27")]
    public async Task NodeWithNoJobRunning_StopsAtOnce_ThroughDraining()
    {
        var log = new TimeoutLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = ShutdownTesting.CreateWorker(store, log);
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await node.RunUntilAsync(() => store.ClaimCalls >= 2, "the worker polled");

            await node.Host.StopAsync(Ct);

            node.Clock.GetUtcNow().Should().BeOnOrBefore(JobNode.Start + TimeSpan.FromMinutes(1));
            node.Host.Node().State.Should().Be(NodeState.Stopped);
            var events = node.Logs.Entries.Where(e => e.EventId.Id is 1026 or 1027).ToList();
            events.Select(e => (e.EventId.Id, e.EventId.Name, e.Level)).Should().Equal(
                (1026, "NodeDraining", LogLevel.Information),
                (1027, "NodeStopped", LogLevel.Information));
            events[0].Value("ShutdownTimeout").Should().Be(TimeSpan.FromSeconds(30), "ShutdownTimeout is 30 seconds by default");
            node.Logged("ShutdownTimeoutPassed").Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-126")]
    public async Task ShutdownTimeoutLongerThanTheLease_TheLeaseIsStillRenewedWhileTheNodeDrains_AndTheJobSucceeds()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(300));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            var renewals = store.RenewCalls;

            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromMinutes(3));
            await Eventually.Async(() => store.RenewCalls >= renewals + 8, "the heartbeat renewed the lease through the drain");

            var job = store.Inner.Job(id);
            (job.State, job.LeaseOwner).Should().Be((JobState.Processing, node.Id));
            job.LeaseExpiresAt.Should().BeAfter(storeClock.GetUtcNow(), "three minutes is three leases, and none has ended");
            stop.IsCompleted.Should().BeFalse();

            log.Run(1).Release();
            await stop.StoppedAsync();

            store.Inner.Job(id).State.Should().Be(JobState.Succeeded);
            node.Logged("LeaseRenewalRefused").Should().BeEmpty();
            node.Logged("ShutdownTimeoutPassed").Should().BeEmpty();
            log.Run(1).Token.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task DrainingNode_RunsNoBackgroundDuty_WhileItsJobsLeasesAreStillRenewed()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(300));
        store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            await node.RunPromotionAsync();
            await node.RunRecoveryAsync();
            await node.RunHeartbeatsAsync();
            var (stop, _) = await node.BeginStopAsync();
            var duties = (store.PromoteCalls, store.RecoverCalls, store.HeartbeatCalls, store.SweepCalls, store.ClaimCalls);
            var renewals = store.RenewCalls;

            await node.AdvanceToAsync(node.Clock.GetUtcNow() + TimeSpan.FromMinutes(2));
            await Eventually.Async(() => store.RenewCalls >= renewals + 5, "the heartbeat renewed the lease through the drain");
            await TimeoutTesting.SettleAsync();

            (store.PromoteCalls, store.RecoverCalls, store.HeartbeatCalls, store.SweepCalls, store.ClaimCalls)
                .Should().Be(duties, "a draining node promotes, recovers, sends heartbeats and claims no more");
            stop.IsCompleted.Should().BeFalse();
            log.Run(1).Release();
            await stop.StoppedAsync();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-123")]
    public async Task DrainingNode_ClaimsNothing_EvenWithAFreeSlot_AndAnotherNodeClaimsWhatItLeft()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var node = ShutdownTesting.CreateWorker(store, log, storeClock, b => b.AddWorker(o => o.Concurrency = 2));
        var states = new ConcurrentQueue<NodeState>();
        store.OnClaim = _ => states.Enqueue(node.Host.Node().State);
        await using (node)
        {
            var first = store.Insert(1, TimeoutBehaviour.IgnoresToken);
            store.Insert(2, TimeoutBehaviour.IgnoresToken);
            try
            {
                await node.Host.StartAsync(Ct);
                await Eventually.Async(() => log.HasStarted(1) && log.HasStarted(2), "both handlers started");
                var left = store.Insert(3, TimeoutBehaviour.Returns);
                var (stop, _) = await node.BeginStopAsync();
                var claims = store.ClaimCalls;

                log.Run(1).Release();
                await Eventually.Async(() => store.Inner.Job(first).State == JobState.Succeeded, "job 1 finished");
                for (var i = 0; i < 10; i++)
                {
                    node.Clock.Advance(node.PollInterval);
                    await Task.Delay(2, Ct);
                }

                node.Host.Node().State.Should().Be(NodeState.Draining, "job 2 is still running");
                store.ClaimCalls.Should().Be(claims, "a draining node claims nothing, though it has a free slot");
                store.Inner.Job(left).State.Should().Be(JobState.Enqueued);

                log.Run(2).Release();
                await stop.StoppedAsync();
                states.Should().OnlyContain(state => state == NodeState.Running, "every claim was answered while the node was running");

                var otherLog = new TimeoutLog();
                await using var other = ShutdownTesting.CreateWorker(store.Inner, otherLog);
                await other.Host.StartAsync(Ct);
                await other.RunUntilAsync(() => store.Inner.Job(left).State == JobState.Succeeded, "the other node ran the job left behind");
                store.Inner.History(left).Single(t => t.Reason == JobTransitionReason.Claimed).Node.Should().Be(other.Id);
            }
            finally
            {
                log.ReleaseAll();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    public async Task DrainingNode_ReportsUnhealthy_SayingItIsShuttingDown()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, b => b.AddHealthCheck());
        store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, _) = await node.BeginStopAsync();

            var health = await node.CheckHealthAsync();

            health.Status.Should().Be(HealthStatus.Unhealthy, "a load balancer stops sending work to a node that is shutting down");
            health.Description.Should().Contain("shutting down");
            log.Run(1).Release();
            await stop.StoppedAsync();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "SCN-4")]
    public async Task ClaimAnsweredAfterTheStopBegan_LandsBeforeTheNodeIsDraining_AndItsJobDrainsLikeAnyOther()
    {
        var log = new TimeoutLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = ShutdownTesting.CreateWorker(store, log);
        using var answered = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var states = new ConcurrentQueue<NodeState>();
        store.OnClaim = claimed =>
        {
            states.Enqueue(node.Host.Node().State);
            if (claimed is not null && !answered.IsSet)
            {
                answered.Set();

                // A real wait as a backstop, so a test that fails cannot hold the claim loop for ever.
                letGo.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
        };
        await using (node)
        {
            try
            {
                // Stored before the start, so the claim loop claims it on a thread of its own, not on one that moves the clock.
                var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
                await node.Host.StartAsync(Ct);
                await Eventually.Async(() => answered.IsSet, "the store answered a claim of the job");

                var stop = Task.Run(() => node.Host.StopAsync(Ct), Ct);
                await TimeoutTesting.SettleAsync();
                var stateWhileTheAnswerIsHeld = node.Host.Node().State;
                letGo.Set();
                await Eventually.Async(() => log.HasStarted(1), "the job claimed as the stop began started");
                var claims = store.ClaimCalls;

                stateWhileTheAnswerIsHeld.Should().Be(NodeState.Running, "the node is Draining only once the claim already sent was answered");
                node.Host.Node().State.Should().Be(NodeState.Draining, "the job it claimed is draining");
                (store.Inner.Job(id).State, store.Inner.Job(id).LeaseOwner).Should().Be((JobState.Processing, node.Id));
                log.Run(1).Release();
                await stop.StoppedAsync();
                store.Inner.Job(id).State.Should().Be(JobState.Succeeded, "it drained like any other in-flight job");
                store.ClaimCalls.Should().Be(claims, "no claim was made after the node was Draining");
                states.Should().OnlyContain(state => state == NodeState.Running);
            }
            finally
            {
                letGo.Set();
                log.ReleaseAll();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "SCN-4")]
    public async Task ClaimAnsweredAfterTheHostStoppedWaitingForIt_IsHandedBackUnrun_AndTheStoppedNodeRunsNothing()
    {
        var log = new TimeoutLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = ShutdownTesting.CreateWorker(store, log);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HoldClaim = answer.Task;
        var id = store.Insert(1, TimeoutBehaviour.Returns);
        using var hostLimit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => store.HeldClaims == 1, "the claim reached a store that does not honour cancellation");

            var stop = Task.Run(() => node.Host.StopAsync(hostLimit.Token), CancellationToken.None);
            await TimeoutTesting.SettleAsync();
            stop.IsCompleted.Should().BeFalse("the node waits for the answer to the claim it sent");
            await hostLimit.CancelAsync();

            // The host may report its own limit running out as a cancelled stop; only that the stop ended matters here.
            await Eventually.Async(() => stop.IsCompleted, "the host's stop ended");
            node.Host.Node().State.Should().Be(NodeState.Stopped);

            answer.SetResult();
            await Eventually.Async(() => store.ReleaseCalls == 1, "the job the late claim took was handed back");
            await TimeoutTesting.SettleAsync();

            log.HasStarted(1).Should().BeFalse("a stopped node runs no job");
            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Enqueued, 0, (string?)null), "the claim's attempt is taken back");
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Shutdown);
            node.Logged("JobReleasedAtShutdown").Should().ContainSingle().Which.Message.Should().Contain(id.Value);
            node.Logged("JobRunFailed").Should().BeEmpty();
            store.ClaimCalls.Should().Be(1, "the loop ends with the late claim");
            node.Host.Node().State.Should().Be(NodeState.Stopped);
        }
        finally
        {
            answer.TrySetResult();
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "SCN-4")]
    public async Task Property_ClaimsRacingTheStop_EachLandsWhileTheNodeRuns_AndItsJobFinishes_OrIsNotMade()
    {
        await RandomCases.ForAllAsync(10, async random =>
        {
            var log = new TimeoutLog();
            var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
            var node = ShutdownTesting.CreateWorker(store, log, configure: b => b.AddWorker(o => o.Concurrency = 2));
            var claimed = new ConcurrentQueue<(NodeState State, JobId? Id)>();
            store.OnClaim = c => claimed.Enqueue((node.Host.Node().State, c?.Job.Id));
            var ids = Enumerable.Range(1, 20).Select(n => store.Insert(n, TimeoutBehaviour.Returns)).ToList();
            await using (node)
            {
                await node.Host.StartAsync(Ct);
                await Task.Delay(random.Next(0, 4), Ct);

                await node.Host.StopAsync(Ct);
                var claims = store.ClaimCalls;
                for (var i = 0; i < 10; i++)
                {
                    node.Clock.Advance(node.PollInterval);
                    await Task.Delay(2, Ct);
                }

                store.ClaimCalls.Should().Be(claims, "the node claims nothing once it has stopped");
                claimed.Should().OnlyContain(c => c.State == NodeState.Running, "every claim was answered while the node was running");
                var landed = claimed.Where(c => c.Id is not null).Select(c => c.Id!).ToHashSet();
                foreach (var id in ids)
                {
                    store.Inner.Job(id).State.Should().Be(landed.Contains(id) ? JobState.Succeeded : JobState.Enqueued, "a claim that landed drained");
                }

                store.ReleaseCalls.Should().Be(0);
            }
        });
    }

    [Fact]
    [Trait("Req", "SCN-4")]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    public async Task GracefulShutdown_OneJobFinishesInTime_TheOtherIgnoresCancellation_TheNodeStopsAndHandsItToOtherNodes()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var node = ShutdownTesting.CreateWorker(store, log, storeClock, b => b.AddWorker(o => o.Concurrency = 2));
        var states = new ConcurrentQueue<NodeState>();
        store.OnClaim = _ => states.Enqueue(node.Host.Node().State);
        var otherLog = new TimeoutLog();
        await using var other = ShutdownTesting.CreateWorker(store.Inner, otherLog);
        await using (node)
        {
            var finishes = store.Insert(1, TimeoutBehaviour.IgnoresToken);
            var ignores = store.Insert(2, TimeoutBehaviour.IgnoresToken);
            try
            {
                await node.Host.StartAsync(Ct);
                await Eventually.Async(() => log.HasStarted(1) && log.HasStarted(2), "both handlers started");

                // 1. The host stops.
                var (stop, stoppedAt) = await node.BeginStopAsync();
                var claims = store.ClaimCalls;
                await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(10));
                log.Run(1).Release();
                await Eventually.Async(() => store.Inner.Job(finishes).State == JobState.Succeeded, "the first job finished in time");
                await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(30) - _oneMillisecond);
                await TimeoutTesting.SettleAsync();
                stop.IsCompleted.Should().BeFalse("the second job still has time");

                // 2. ShutdownTimeout passes: the remaining job's token is cancelled and its lease released.
                node.Clock.Advance(_oneMillisecond);
                await stop.StoppedAsync();

                node.Host.Node().State.Should().Be(NodeState.Stopped);
                log.Run(1).Token.IsCancellationRequested.Should().BeFalse();
                log.Run(2).Token.IsCancellationRequested.Should().BeTrue();
                log.Run(2).HasEnded.Should().BeFalse();
                var handedBack = store.Inner.Job(ignores);
                (handedBack.State, handedBack.Attempt, handedBack.LeaseOwner).Should().Be((JobState.Enqueued, 0, (string?)null));
                var shutdown = store.Inner.History(ignores)[^1];
                (shutdown.From, shutdown.To, shutdown.Reason, shutdown.Node).Should().Be((JobState.Processing, JobState.Enqueued, JobTransitionReason.Shutdown, node.Id));
                store.ReleaseCalls.Should().Be(1);
                var released = node.Logged("JobReleasedAtShutdown").Should().ContainSingle().Subject;
                (released.EventId.Id, released.Level).Should().Be((2095, LogLevel.Information));
                released.Message.Should().Contain(ignores.Value).And.Contain(node.Id);
                store.ClaimCalls.Should().Be(claims, "it claimed nothing after the host stopped");
                states.Should().OnlyContain(state => state == NodeState.Running);

                await other.Host.StartAsync(Ct);
                await other.RunUntilAsync(() => otherLog.HasStarted(2), "another node claimed the job handed back");
                var claimedElsewhere = store.Inner.Job(ignores);
                (claimedElsewhere.State, claimedElsewhere.Attempt, claimedElsewhere.LeaseOwner).Should().Be((JobState.Processing, 1, other.Id));
            }
            finally
            {
                log.ReleaseAll();
                otherLog.ReleaseAll();
            }
        }
    }

    [Theory]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseThatFails_StillStopsTheNode_AndTheJobIsRecoveredOnceItsLeaseEnds_WithItsAttemptCounted(bool lastAttempt)
    {
        var log = new TimeoutLog();
        var otherLog = new TimeoutLog();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var node = ShutdownTesting.CreateWorker(store, log, configuration: ShutdownTesting.ShutdownTimeout(5));
        await using var other = ShutdownTesting.CreateWorker(store.Inner, otherLog);
        var attempt = lastAttempt ? 3 : 1;
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, maxAttempts: 3, attempt: attempt);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, attempt), "the handler started");
            var outage = new IOException("The database did not answer.");
            store.ReleaseFailure = outage;

            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(5));
            await stop.StoppedAsync();

            node.Host.Node().State.Should().Be(NodeState.Stopped, "a store outage never holds the stop up");
            store.ReleaseCalls.Should().Be(1, "the release is attempted once");
            var failed = node.Logged("JobReleaseFailed").Should().ContainSingle().Subject;
            (failed.EventId.Id, failed.Level, failed.Exception).Should().Be((2097, LogLevel.Warning, (Exception?)outage));
            failed.Message.Should().Contain(id.Value);
            var left = store.Inner.Job(id);
            (left.State, left.Attempt, left.LeaseOwner).Should().Be((JobState.Processing, attempt, node.Id), "the job is left to its lease");

            storeClock.Now = left.LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await other.Host.StartAsync(Ct);

            if (lastAttempt)
            {
                await other.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "lease expiry dead-lettered the job");
                var last = store.Inner.History(id)[^1];
                (last.Reason, last.Node, store.Inner.Job(id).Attempt).Should().Be((JobTransitionReason.Interrupted, other.Id, 3));
            }
            else
            {
                await other.RunUntilAsync(() => otherLog.HasStarted(1, attempt: 2), "lease expiry gave the job to another node");
                store.Inner.History(id).Select(t => t.Reason).TakeLast(3).Should().Equal(
                    JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed);
                store.Inner.Job(id).Attempt.Should().Be(2, "the attempt cut short by the shutdown counts when its release failed");
            }
        }
        finally
        {
            log.ReleaseAll();
            otherLog.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-140")]
    [InlineData(TimeoutBehaviour.IgnoresToken, JobState.Enqueued)]
    [InlineData(TimeoutBehaviour.ReturnsBeforeItsTokenCallbackEnds, JobState.Succeeded)]
    public async Task StoreWriteThatHangsAfterShutdownTimeout_HoldsTheStopOnlyUntilTheHostStopsWaiting(TimeoutBehaviour behaviour, JobState landed)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, behaviour);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HoldRelease = answer.Task;
        store.HoldOutcome = answer.Task;
        using var hostLimit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var signalBlocks = behaviour == TimeoutBehaviour.ReturnsBeforeItsTokenCallbackEnds;
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1) && (!signalBlocks || log.Run(1).IsHoldingTheSignal), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync(hostLimit.Token);
            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(5));
            await Eventually.Async(() => store.HeldReleases + store.HeldOutcomes == 1, "the node's write reached a store that does not answer");
            if (signalBlocks)
            {
                // Lets the token's callback end, so the node checks the run while its write is unanswered.
                log.Run(1).Release();
            }

            await TimeoutTesting.SettleAsync();
            stop.IsCompleted.Should().BeFalse("the node waits for the write while the host waits for the node");

            await hostLimit.CancelAsync();
            await stop.StoppedAsync();

            node.Host.Node().State.Should().Be(NodeState.Stopped, "a store that does not answer holds the stop up no longer than the host's limit");
            store.Inner.Job(id).State.Should().Be(JobState.Processing, "the write has not landed yet");
            answer.SetResult();
            await Eventually.Async(() => store.Inner.Job(id).State == landed, "the write landed once the store answered");
        }
        finally
        {
            answer.TrySetResult();
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-138")]
    public async Task JobThatTimedOutBeforeTheStop_CountsAsInFlight_SoTheNodeStopsOnlyOnceItSettles_WhenThatComesFirst()
    {
        var grace = TimeSpan.FromSeconds(30);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(60));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, TimeSpan.FromMinutes(1));
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var signal = JobNode.Start + TimeSpan.FromMinutes(1);
            await node.AdvanceToAsync(signal);
            await Eventually.Async(() => node.Timers!.StartsOf(grace).Contains(signal), "the timeout signalled the token and the grace period started");
            await node.AdvanceToAsync(signal + TimeSpan.FromSeconds(1));

            var (stop, _) = await node.BeginStopAsync();
            await node.AdvanceToAsync(signal + grace - _oneMillisecond);
            await TimeoutTesting.SettleAsync();
            stop.IsCompleted.Should().BeFalse("the timed-out job has not settled, and ShutdownTimeout has not passed");
            store.Inner.Job(id).State.Should().Be(JobState.Processing);

            node.Clock.Advance(_oneMillisecond);
            await stop.StoppedAsync();

            node.Clock.GetUtcNow().Should().Be(signal + grace, "the node stopped once the job settled, long before ShutdownTimeout passed");
            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((JobState.Failed, 1));
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Timeout);
            store.ReleaseCalls.Should().Be(0);
            node.Logged("ShutdownTimeoutPassed").Should().BeEmpty();
            node.Logged("HandlerAbandoned").Should().ContainSingle();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-29")]
    public async Task JobWhoseCancellationWasRequestedBeforeTheCheck_IsCancelledNotHandedBack_AndTheNodeStopsAfterThatWrite()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            (await store.Inner.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();

            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(5));
            await stop.StoppedAsync();

            node.Host.Node().State.Should().Be(NodeState.Stopped);
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue();
            log.Run(1).HasEnded.Should().BeFalse("the node stops without waiting for the abandoned handler");
            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Cancelled, 1, (string?)null), "its cancellation, not a release, decides it");
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.Reason, cancelled.Node).Should().Be((JobState.Processing, JobTransitionReason.Cancelled, node.Id));
            store.Inner.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Shutdown);
            store.ReleaseCalls.Should().Be(0, "a job whose cancellation was requested is not offered for release");
            node.Logged("JobReleasedAtShutdown").Should().BeEmpty();
            node.Logged("JobReleaseRefused").Should().BeEmpty();
            node.Logged("HandlerAbandonedAtShutdown").Should().ContainSingle().Which.Message.Should().Contain(id.Value).And.Contain("cancelled");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    public async Task HostThatStopsWaitingBeforeShutdownTimeout_HasTheJobsHandedBackAtOnce_AndIsToldWhichLimitToRaise()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        using var hostLimit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync(hostLimit.Token);
            await node.AdvanceToAsync(stoppedAt + TimeSpan.FromSeconds(5));
            await TimeoutTesting.SettleAsync();
            log.Run(1).Token.IsCancellationRequested.Should().BeFalse();

            await hostLimit.CancelAsync();
            await stop.StoppedAsync();

            node.Clock.GetUtcNow().Should().Be(stoppedAt + TimeSpan.FromSeconds(5));
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue("the hand-back is brought forward, never skipped");
            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((JobState.Enqueued, 0));
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Shutdown);
            var entry = node.Logged("WorkerStoppedWithRunningJobs").Should().ContainSingle().Subject;
            (entry.EventId.Id, entry.Level, entry.Value("Count"), entry.Value("ShutdownTimeout"))
                .Should().Be((2037, LogLevel.Warning, (object?)1, (object?)TimeSpan.FromSeconds(30)));
            entry.Message.Should().Contain("HostOptions.ShutdownTimeout").And.Contain("Bellhop:ShutdownTimeout");
            node.Logged("ShutdownTimeoutPassed").Should().BeEmpty();
            node.Host.Node().State.Should().Be(NodeState.Stopped);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    public async Task Property_DrainingNode_AlwaysStops_OnlyOnceItsJobsHaveFinished_OrShutdownTimeoutHasPassedAndEveryRemainingJobWasSignalledAndHandedBack()
    {
        TimeoutBehaviour[] behaviours =
        [
            TimeoutBehaviour.IgnoresToken,
            TimeoutBehaviour.HonoursItsTokenOnRelease,
            TimeoutBehaviour.ThrowsWhenSignalled,
            TimeoutBehaviour.ReturnsWhenSignalled,
            TimeoutBehaviour.ThrowsOtherWhenSignalled,
        ];
        var step = TimeSpan.FromSeconds(2);
        await RandomCases.ForAllAsync(10, async random =>
        {
            var shutdownTimeout = TimeSpan.FromSeconds(2 * random.Next(3, 16));
            var count = random.Next(1, 5);
            var log = new TimeoutLog();

            // The store's clock stands still, so no lease ends and no retry comes due: each job's first run is its only one.
            var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
            var outage = random.Chance();
            if (outage)
            {
                store.ReleaseFailure = new IOException("The database did not answer.");
            }

            var configuration = new Dictionary<string, string?>
            {
                ["Bellhop:ShutdownTimeout"] = shutdownTimeout.ToString("c", CultureInfo.InvariantCulture),
                ["Bellhop:TimeoutGracePeriod"] = "00:00:10",
            };
            await using var node = ShutdownTesting.CreateWorker(store, log, configure: b => b.AddWorker(o => o.Concurrency = count), configuration: configuration);
            var jobs = new List<(JobId Id, TimeoutBehaviour Behaviour, TimeSpan? Timeout, TimeSpan? ReleaseAfter, bool Fail)>();
            for (var n = 0; n < count; n++)
            {
                var behaviour = random.Pick(behaviours);
                TimeSpan? timeout = random.Chance() ? TimeSpan.FromSeconds(random.Next(5, 60)) : null;
                TimeSpan? releaseAfter = random.Chance() ? TimeSpan.FromSeconds(2 * random.Next(0, 20)) : null;
                jobs.Add((store.Insert(n, behaviour, timeout), behaviour, timeout, releaseAfter, random.Chance()));
            }

            var context = $"ShutdownTimeout {shutdownTimeout}, release outage {outage}, jobs {string.Join("; ", jobs)}";
            try
            {
                await node.Host.StartAsync(Ct);
                await Eventually.Async(() => Enumerable.Range(0, count).All(n => log.HasStarted(n)), "every handler started");
                await node.AdvanceToAsync(JobNode.Start + TimeSpan.FromSeconds(2 * random.Next(0, 15)));

                var (stop, stoppedAt) = await node.BeginStopAsync();
                var deadline = stoppedAt + shutdownTimeout;
                while (true)
                {
                    var now = node.Clock.GetUtcNow();
                    for (var n = 0; n < count; n++)
                    {
                        if (jobs[n].ReleaseAfter is { } after && stoppedAt + after <= now)
                        {
                            log.Run(n).Release(jobs[n].Fail);
                        }
                    }

                    // A short settle: a stop seen a step late is still judged by what the node logged, not by the clock.
                    for (var i = 0; i < 5; i++)
                    {
                        await Task.Delay(2, Ct);
                    }

                    if (now < deadline)
                    {
                        node.Logged("ShutdownTimeoutPassed").Should().BeEmpty($"ShutdownTimeout has not passed at {now - stoppedAt}; {context}");
                    }

                    if (stop.IsCompleted)
                    {
                        break;
                    }

                    if (now >= deadline)
                    {
                        await stop.StoppedAsync();
                        break;
                    }

                    await node.AdvanceToAsync(now + step);
                }

                await stop;
                await TimeoutTesting.SettleAsync();

                node.Host.Node().State.Should().Be(NodeState.Stopped, context);
                foreach (var (id, _, _, _, _) in jobs)
                {
                    store.Inner.History(id).Count(t => t.From == JobState.Processing).Should().BeLessThanOrEqualTo(1, $"one outcome per run; {context}");
                }

                if (node.Logged("ShutdownTimeoutPassed").Count == 0)
                {
                    // The node stopped because every job in flight had finished.
                    store.ReleaseCalls.Should().Be(0, context);
                    jobs.Should().OnlyContain(j => store.Inner.Job(j.Id).State != JobState.Processing, $"every job had finished; {context}");
                    return;
                }

                node.Clock.GetUtcNow().Should().BeOnOrAfter(deadline, context);
                for (var n = 0; n < count; n++)
                {
                    if (!log.Run(n).HasEnded)
                    {
                        log.Run(n).Token.IsCancellationRequested.Should().BeTrue($"job {n} still runs, so its token was signalled; {context}");
                    }

                    var job = store.Inner.Job(jobs[n].Id);
                    if (job.State == JobState.Processing)
                    {
                        var why = node.Logs.Entries.Where(e => e.EventId.Name is "JobReleaseFailed" or "TimedOutJobLeftAtShutdown")
                            .Where(e => e.Message.Contains(jobs[n].Id.Value, StringComparison.Ordinal));
                        why.Should().ContainSingle($"job {n} is left processing only when its release failed or it had timed out; {context}");
                    }
                    else if (job.State == JobState.Enqueued)
                    {
                        (store.Inner.History(jobs[n].Id)[^1].Reason, job.Attempt).Should().Be((JobTransitionReason.Shutdown, 0), context);
                    }
                }

                var attempted = node.Logged("JobReleasedAtShutdown").Count + node.Logged("JobReleaseRefused").Count + node.Logged("JobReleaseFailed").Count;
                store.ReleaseCalls.Should().Be(attempted, $"each release was attempted once, and its outcome logged; {context}");
                node.Logged("JobReleasedAtShutdown").Should().HaveCount(jobs.Count(j => store.Inner.Job(j.Id).State == JobState.Enqueued), context);
            }
            finally
            {
                log.ReleaseAll();
            }
        });
    }
}
