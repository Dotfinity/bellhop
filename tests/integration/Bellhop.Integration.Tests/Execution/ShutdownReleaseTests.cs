using System.Collections.Concurrent;
using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// Once ShutdownTimeout has passed on a draining node, the handlers still running have their token signalled, and each
/// run is checked once: a job whose handler is still running, or threw OperationCanceledException for the shutdown, is
/// released with its attempt taken back; one whose handler ended otherwise keeps its own outcome; one whose timeout
/// signalled first is left on its timeout path. Worker hosts over the in-memory store, with fake clocks.
/// </summary>
public sealed class ShutdownReleaseTests
{
    private static readonly TimeSpan _fiveSeconds = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _oneMillisecond = TimeSpan.FromMilliseconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-139")]
    public async Task HandlerStillRunningWhenShutdownTimeoutPasses_HasItsTokenSignalled_WhileItsJobIsStillProcessing()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var atTheSignal = new ConcurrentQueue<(JobState State, int Attempt, int Releases)>();
            log.Run(1).Token.Register(() =>
            {
                var job = store.Inner.Job(id);
                atTheSignal.Enqueue((job.State, job.Attempt, store.ReleaseCalls));
            });
            var (stop, stoppedAt) = await node.BeginStopAsync();

            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();

            atTheSignal.Should().Equal([(JobState.Processing, 1, 0)], "the token is signalled first, and the job's outcome follows");
            store.Inner.Job(id).State.Should().Be(JobState.Enqueued);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "INV-116")]
    [InlineData(TimeoutBehaviour.IgnoresToken, 1)]
    [InlineData(TimeoutBehaviour.IgnoresToken, 5)]
    [InlineData(TimeoutBehaviour.ThrowsWhenSignalled, 1)]
    [InlineData(TimeoutBehaviour.ThrowsWhenSignalled, 5)]
    [InlineData(TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds, 1)]
    [InlineData(TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds, 5)]
    [InlineData(TimeoutBehaviour.BlocksIgnoringToken, 1)]
    public async Task HandlerStillRunning_OrThrowingOperationCanceledForTheShutdown_IsReleased_WithItsAttemptTakenBack_AndNeverFailed(
        TimeoutBehaviour behaviour, int attempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(
            store,
            log,
            storeClock,
            b => b.AddObserver<FailureObserver>(events).Services.AddSingleton<IRetryPolicy>(policy),
            ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, behaviour, maxAttempts: 5, attempt: attempt);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(
                () => log.HasStarted(1, attempt) && (behaviour != TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds || log.Run(1, attempt).IsHoldingTheSignal),
                "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();

            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            if (behaviour == TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds)
            {
                // The handler has thrown before the node checks its run.
                await Eventually.Async(() => log.Run(1, attempt).HasEnded, "the handler threw for the shutdown");
                await TimeoutTesting.SettleAsync();
                log.Run(1, attempt).Release();
            }

            await stop.StoppedAsync();

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner, job.RetryAt).Should().Be(
                (JobState.Enqueued, attempt - 1, (string?)null, (DateTimeOffset?)null), "the interrupted attempt is not counted, even the last one");
            var released = store.Inner.History(id)[^1];
            (released.From, released.To, released.Reason, released.Node, released.Failure).Should().Be(
                (JobState.Processing, JobState.Enqueued, JobTransitionReason.Shutdown, node.Id, (JobFailure?)null));
            store.Inner.History(id).Count(t => t.From == JobState.Processing).Should().Be(1, "the run has exactly one outcome");
            var logged = node.Logged("JobReleasedAtShutdown").Should().ContainSingle().Subject;
            (logged.EventId.Id, logged.Level).Should().Be((2095, LogLevel.Information));
            logged.Message.Should().Contain(id.Value).And.Contain($"attempt {attempt}");
            (store.FailureCalls, store.CompletionCalls).Should().Be((0, 0), "a shutdown is not the job's failure");
            policy.Asked.Should().BeEmpty();
            events.Of(id).Should().BeEmpty("no OnFailed or OnDeadLettered is raised");
            node.Logged("JobExecutionFailed").Should().BeEmpty();
            node.Logged("JobTimedOut").Should().BeEmpty();
            node.Logged("JobRunFailed").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-128")]
    [InlineData(TimeoutBehaviour.IgnoresToken, false)]
    [InlineData(TimeoutBehaviour.IgnoresToken, true)]
    [InlineData(TimeoutBehaviour.HonoursItsTokenOnRelease, false)]
    public async Task ReleasedHandler_ThatReturnsOrThrowsLater_WritesNothing(TimeoutBehaviour behaviour, bool lateThrow)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, behaviour);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();
            var released = store.Inner.Job(id);
            var history = store.Inner.History(id).Count;

            log.Run(1).Release(lateThrow);
            await Eventually.Async(() => log.Run(1).HasEnded, "the released handler ended");
            await TimeoutTesting.SettleAsync();

            store.Inner.Job(id).Should().BeEquivalentTo(released, "whatever the released handler returns or throws is not written");
            store.Inner.History(id).Should().HaveCount(history);
            (store.CompletionCalls, store.FailureCalls).Should().Be((0, 0));
            node.Logged("JobExecutionFailed").Should().BeEmpty();
            node.Logged("JobSucceeded").Should().BeEmpty();
            node.Logged("JobRunFailed").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    [InlineData(TimeoutBehaviour.ReturnsBeforeItsTokenCallbackEnds, 1, JobState.Succeeded, JobTransitionReason.Succeeded)]
    [InlineData(TimeoutBehaviour.ThrowsOtherBeforeItsTokenCallbackEnds, 1, JobState.Failed, JobTransitionReason.Failed)]
    [InlineData(TimeoutBehaviour.ThrowsOtherBeforeItsTokenCallbackEnds, 5, JobState.DeadLettered, JobTransitionReason.AttemptsExhausted)]
    public async Task HandlerThatReturnsOrThrowsAnotherExceptionBeforeTheCheck_IsNotReleased_AndTakesItsOwnPath_WithTheAttemptCounted(
        TimeoutBehaviour behaviour, int attempt, JobState state, JobTransitionReason reason)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, behaviour, maxAttempts: 5, attempt: attempt);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, attempt) && log.Run(1, attempt).IsHoldingTheSignal, "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();

            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await Eventually.Async(() => store.Inner.Job(id).State == state, $"the run wrote {state} before the node checked it");
            log.Run(1, attempt).Release();
            await stop.StoppedAsync();

            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((state, attempt), "the attempt counts");
            var ended = store.Inner.History(id)[^1];
            (ended.From, ended.Reason, ended.Node).Should().Be((JobState.Processing, reason, node.Id));
            store.Inner.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Shutdown);
            store.ReleaseCalls.Should().Be(0, "a run that ended with its own outcome is not released");
            node.Logged("JobReleasedAtShutdown").Should().BeEmpty();
            node.Logged("JobExecutionFailed").Should().HaveCount(state == JobState.Succeeded ? 0 : 1);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [InlineData(TimeoutBehaviour.ReturnsBeforeItsTokenCallbackEnds, JobState.Succeeded)]
    [InlineData(TimeoutBehaviour.ThrowsOtherBeforeItsTokenCallbackEnds, JobState.Failed)]
    public async Task HandlerThatEndedWithItsOwnOutcomeBeforeTheCheck_IsWaitedFor_SoTheNodeStopsOnlyOnceThatOutcomeIsWritten(
        TimeoutBehaviour behaviour, JobState state)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, behaviour);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HoldOutcome = answer.Task;
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1) && log.Run(1).IsHoldingTheSignal, "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await Eventually.Async(() => store.HeldOutcomes == 1, "the run began to write its own outcome");

            // Lets the token's callback end, so the node checks the run while its write is still unanswered.
            log.Run(1).Release();
            await TimeoutTesting.SettleAsync();

            stop.IsCompleted.Should().BeFalse("the node waits for the outcome its run is writing, as a store with real I/O answers later");
            node.Host.Node().State.Should().Be(NodeState.Draining);
            answer.SetResult();
            await stop.StoppedAsync();
            (store.Inner.Job(id).State, store.Inner.Job(id).Attempt).Should().Be((state, 1));
            store.ReleaseCalls.Should().Be(0);
        }
        finally
        {
            answer.TrySetResult();
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    public async Task Property_HandlerEndingWhileTheNodeChecksItsRun_EndsWithExactlyOneOutcome()
    {
        TimeoutBehaviour[] behaviours = [TimeoutBehaviour.ReturnsWhenSignalled, TimeoutBehaviour.ThrowsOtherWhenSignalled];
        var outcomes = new ConcurrentQueue<JobTransitionReason>();
        await RandomCases.ForAllAsync(16, async random =>
        {
            var behaviour = random.Pick(behaviours);
            var log = new TimeoutLog();
            var (store, storeClock) = RetryTesting.FollowingStore();
            await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
            var id = store.Insert(1, behaviour);
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();

            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();
            await Eventually.Async(() => log.Run(1).HasEnded, "the handler ended");
            await TimeoutTesting.SettleAsync();

            var ends = store.Inner.History(id).Where(t => t.From == JobState.Processing).ToList();
            var end = ends.Should().ContainSingle($"one outcome for a handler that {behaviour}").Subject;
            var own = behaviour == TimeoutBehaviour.ReturnsWhenSignalled ? JobTransitionReason.Succeeded : JobTransitionReason.Failed;
            end.Reason.Should().BeOneOf(own, JobTransitionReason.Shutdown);
            store.Inner.Job(id).Attempt.Should().Be(end.Reason == JobTransitionReason.Shutdown ? 0 : 1);
            (store.CompletionCalls + store.FailureCalls + store.ReleaseCalls).Should().Be(1, "exactly one of the run and the check writes");
            node.Logged("JobCompletionRefused").Should().BeEmpty();
            node.Logged("JobReleaseRefused").Should().BeEmpty();
            outcomes.Enqueue(end.Reason);
        });

        outcomes.Should().HaveCount(16);
    }

    [Theory]
    [Trait("Req", "SCN-115")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "INV-128")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownHandsAnUnfinishedJobToAnotherNode_WhichRunsItAsAttemptOne_WhileTheOldHandlersResultChangesNothing(bool oldHandlerThrows)
    {
        // The store's clock stands still, so no lease ends: node B can only get the job through the release.
        var shared = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (logA, logB) = (new TimeoutLog(), new TimeoutLog());
        await using var a = ShutdownTesting.CreateWorker(shared, logA, configuration: ShutdownTesting.ShutdownTimeout(5));
        await using var b = ShutdownTesting.CreateWorker(shared, logB);
        var id = a.Store.Insert(1, TimeoutBehaviour.IgnoresToken, maxAttempts: 3);
        try
        {
            await a.Host.StartAsync(Ct);
            await Eventually.Async(() => logA.HasStarted(1), "node A is processing j");
            await b.Host.StartAsync(Ct);
            var leaseOfA = shared.Job(id).LeaseExpiresAt!.Value;

            // 1. A is draining, ShutdownTimeout passes, and j's token is cancelled.
            var (stop, stoppedAt) = await a.BeginStopAsync();
            await a.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();
            logA.Run(1).Token.IsCancellationRequested.Should().BeTrue();

            // 2. j's lease is released, 3. and B claims it.
            await b.RunUntilAsync(() => logB.HasStarted(1), "node B claimed j");

            var onB = shared.Job(id);
            (onB.State, onB.LeaseOwner, onB.Attempt).Should().Be((JobState.Processing, b.Id, 1), "the run interrupted by the shutdown was not counted");
            shared.History(id).Select(t => (t.From, t.To, t.Reason, t.Node)).TakeLast(3).Should().Equal(
                (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, a.Id),
                (JobState.Processing, JobState.Enqueued, JobTransitionReason.Shutdown, a.Id),
                (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, b.Id));
            shared.History(id)[^1].At.Should().BeBefore(leaseOfA, "B claimed j at once, before A's lease would have ended");
            logA.Run(1).HasEnded.Should().BeFalse("A's old handler still runs while B runs the job");

            var history = shared.History(id).Count;
            logA.Run(1).Release(oldHandlerThrows);
            await Eventually.Async(() => logA.Run(1).HasEnded, "A's old handler ended");
            await TimeoutTesting.SettleAsync();

            var afterOld = shared.Job(id);
            (afterOld.State, afterOld.LeaseOwner, afterOld.Attempt, afterOld.LeaseExpiresAt).Should().Be(
                (JobState.Processing, b.Id, 1, onB.LeaseExpiresAt), "the old run's result is fenced off");
            shared.History(id).Should().HaveCount(history);
            (a.Store.CompletionCalls, a.Store.FailureCalls).Should().Be((0, 0));

            logB.Run(1).Release();
            await b.RunUntilAsync(() => shared.Job(id).State == JobState.Succeeded, "node B's run succeeded");
            (shared.History(id)[^1].Node, shared.Job(id).Attempt).Should().Be((b.Id, 1));
        }
        finally
        {
            logA.ReleaseAll();
            logB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "INV-128")]
    public async Task RunThatLostItsLeaseToAnotherNode_IsNotReleasedAtShutdown_AndTheOtherNodeKeepsTheJob()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var log = new TimeoutLog();
        await using var a = ShutdownTesting.CreateWorker(shared, log, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = a.Store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await a.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "node A started the job");
            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await shared.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            await shared.ClaimJobAsync(new JobClaim("node-b", ["default"], ["TimeoutJob"], TimeSpan.FromSeconds(60)), Ct);
            var onB = shared.Job(id);
            var history = shared.History(id).Count;

            var (stop, stoppedAt) = await a.BeginStopAsync();
            await a.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();

            shared.Job(id).Should().BeEquivalentTo(onB, "node A's run no longer holds j's lease");
            (onB.State, onB.LeaseOwner, onB.Attempt).Should().Be((JobState.Processing, "node-b", 2));
            shared.History(id).Should().HaveCount(history);
            a.Logged("JobReleasedAtShutdown").Should().BeEmpty();
            a.Logged("JobReleaseRefused").Should().ContainSingle().Which.Message.Should().Contain(id.Value);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-127")]
    public async Task JobReleasedAndThenSucceededElsewhere_WhoseSuccessAnswerWasLost_IsSeenAsSucceeded_NotRefused()
    {
        var shared = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (logA, logB, eventsB) = (new TimeoutLog(), new TimeoutLog(), new EventLog());
        await using var a = ShutdownTesting.CreateWorker(shared, logA, configuration: ShutdownTesting.ShutdownTimeout(5));
        await using var b = ShutdownTesting.CreateWorker(shared, logB, configure: c => c.AddObserver<RecordingObserver>(eventsB));
        var id = a.Store.Insert(1, TimeoutBehaviour.IgnoresToken);
        var lost = 1;
        b.Store.OnCompleted = (_, _) =>
        {
            if (Interlocked.Exchange(ref lost, 0) == 1)
            {
                throw new IOException("The answer to the success write was lost.");
            }
        };
        try
        {
            await a.Host.StartAsync(Ct);
            await Eventually.Async(() => logA.HasStarted(1), "node A started the job");
            var (stop, stoppedAt) = await a.BeginStopAsync();
            await a.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();
            await b.Host.StartAsync(Ct);
            await b.RunUntilAsync(() => logB.HasStarted(1), "node B claimed the job");

            logB.Run(1).Release();
            await b.RunUntilAsync(() => b.Logged("JobSucceeded").Count + b.Logged("JobCompletionRefused").Count > 0, "node B tried its success write again");

            shared.Job(id).State.Should().Be(JobState.Succeeded);
            b.Store.CompletionCalls.Should().Be(2, "the first write's answer was lost");
            b.Logged("JobCompletionRefused").Should().BeEmpty("the history shows B's own earlier write, after A's release");
            b.Logged("JobSucceeded").Should().ContainSingle();
            await Eventually.Async(() => eventsB.Of(id).Any(e => e.Event == "OnSucceeded"), "OnSucceeded was raised");
        }
        finally
        {
            logA.ReleaseAll();
            logB.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "SCN-124")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-186")]
    [InlineData(TimeoutBehaviour.IgnoresToken, 1, JobState.Failed)]
    [InlineData(TimeoutBehaviour.IgnoresToken, 3, JobState.DeadLettered)]
    [InlineData(TimeoutBehaviour.HonoursItsTokenOnRelease, 1, JobState.Failed)]
    [InlineData(TimeoutBehaviour.HonoursItsTokenOnRelease, 3, JobState.DeadLettered)]
    public async Task JobThatTimedOutBeforeTheShutdown_IsNeverReleased_AndSettlesAsATimeout_WithItsAttemptCounted(
        TimeoutBehaviour behaviour, int attempt, JobState settled)
    {
        var grace = TimeSpan.FromSeconds(30);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, behaviour, TimeSpan.FromMinutes(1), maxAttempts: 3, attempt: attempt);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, attempt), "j is processing");

            // 1. j runs past its timeout, and its timeout token is signalled.
            var signal = JobNode.Start + TimeSpan.FromMinutes(1);
            await node.AdvanceToAsync(signal);
            await Eventually.Async(() => node.Timers!.StartsOf(grace).Contains(signal), "the grace period started");
            await node.AdvanceToAsync(signal + TimeSpan.FromSeconds(1));

            // 2. n1 is draining, and ShutdownTimeout passes.
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();

            // 3. n1 does not release j.
            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Processing, attempt, node.Id));
            store.ReleaseCalls.Should().Be(0, "a job whose timeout signalled first is never released");
            store.Inner.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Shutdown);
            var left = node.Logged("TimedOutJobLeftAtShutdown").Should().ContainSingle().Subject;
            (left.EventId.Id, left.Level).Should().Be((2098, LogLevel.Warning));
            left.Message.Should().Contain(id.Value).And.Contain($"attempt {attempt} of 3");

            // Its timeout path settles it: the handler throws within the grace period, or is abandoned at its end.
            if (behaviour == TimeoutBehaviour.HonoursItsTokenOnRelease)
            {
                log.Run(1, attempt).Release();
            }
            else
            {
                await node.AdvanceToAsync(signal + grace);
            }

            await Eventually.Async(() => store.Inner.Job(id).State == settled, $"j was {settled} as a timeout");
            var ended = store.Inner.History(id)[^1];
            (ended.From, ended.Reason, store.Inner.Job(id).Attempt).Should().Be((JobState.Processing, JobTransitionReason.Timeout, attempt));
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "SCN-124")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-132")]
    public async Task JobThatTimedOutBeforeTheShutdown_AndNeverSettles_IsRecoveredOnceItsLeaseEnds_WithItsAttemptCounted()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (log, otherLog) = (new TimeoutLog(), new TimeoutLog());
        await using var node = ShutdownTesting.CreateWorker(shared, log, configuration: ShutdownTesting.ShutdownTimeout(5));
        await using var other = ShutdownTesting.CreateWorker(shared, otherLog);
        var id = node.Store.Insert(1, TimeoutBehaviour.IgnoresToken, TimeSpan.FromMinutes(1), maxAttempts: 3);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "j is processing");
            await node.AdvanceToAsync(JobNode.Start + TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue("j timed out");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();

            storeClock.Now = shared.Job(id).LeaseExpiresAt!.Value + TimeSpan.FromSeconds(1);
            await other.Host.StartAsync(Ct);
            await other.RunUntilAsync(() => otherLog.HasStarted(1, attempt: 2), "another node ran j once its lease ended");

            shared.History(id).Select(t => t.Reason).Should().NotContain(JobTransitionReason.Shutdown);
            shared.History(id).Select(t => t.Reason).TakeLast(2).Should().Equal(JobTransitionReason.Interrupted, JobTransitionReason.Claimed);
            shared.Job(id).Attempt.Should().Be(2, "the timed-out attempt counts");
        }
        finally
        {
            log.ReleaseAll();
            otherLog.ReleaseAll();
        }
    }
}
