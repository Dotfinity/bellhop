using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A run that lasts longer than its timeout has its handler's token signalled, and one still going TimeoutGracePeriod
/// later, or that throws OperationCanceledException within it, fails with reason Timeout: retried, or dead-lettered.
/// Worker hosts over the in-memory store, with fake clocks the tests move to the tick.
/// </summary>
public sealed class TimeoutTests
{
    private static readonly TimeSpan _oneMinute = TimeSpan.FromMinutes(1);
    // Timers count in whole milliseconds, so a millisecond is the smallest step that tells two moments apart.
    private static readonly TimeSpan _oneMillisecond = TimeSpan.FromMilliseconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "REQ-137")]
    public async Task NoTimeoutSet_SignalsTheHandlersToken_OnceTheRunHasLastedLongerThanFiveMinutes_AndNotBefore()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log);
        JobId id;
        await using (var client = await JobNode.StartAsync(store.Inner, configure: b => b.AddTimeoutJobs(new TimeoutLog())))
        {
            id = (await client.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.IgnoresToken), ct: Ct)).JobId;
        }

        try
        {
            // Claimed as the worker starts, before its clock moves, so the run counts from JobNode.Start.
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var run = log.Run(1);

            await node.AdvanceToAsync(JobNode.Start + TimeSpan.FromMinutes(5) - _oneMillisecond);
            run.Token.IsCancellationRequested.Should().BeFalse("the run has not yet lasted 5 minutes");
            store.Inner.Job(id).State.Should().Be(JobState.Processing);

            node.Clock.Advance(_oneMillisecond);
            run.Token.IsCancellationRequested.Should().BeTrue("the run has now lasted its 5-minute default");
            await Eventually.Async(() => node.Logged("JobTimeoutSignalled").Count == 1, "the signal was logged");
            var signalled = node.Logged("JobTimeoutSignalled").Single();
            (signalled.EventId.Id, signalled.Level).Should().Be((2090, LogLevel.Warning));
            signalled.Message.Should().Contain(id.Value).And.Contain("00:05:00");
            store.Inner.Job(id).State.Should().Be(JobState.Processing, "the signal alone ends nothing");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "REQ-137")]
    [Trait("Req", "INV-123")]
    [InlineData(false, false, 90)]
    [InlineData(true, false, 150)]
    [InlineData(false, true, 200)]
    [InlineData(true, true, 200)]
    public async Task TimeoutSetByAttribute_Fluently_OrPerEnqueue_IsTheOneTheRunIsSignalledAfter(bool fluent, bool perEnqueue, int expectedSeconds)
    {
        var expected = TimeSpan.FromSeconds(expectedSeconds);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, b =>
        {
            if (fluent)
            {
                b.ConfigureJob<AttributedTimeoutJob>(m => m.Timeout(TimeSpan.FromSeconds(150)));
            }
        });
        await node.Host.StartAsync(Ct);

        await node.Client.EnqueueAsync(new AttributedTimeoutJob(1), new EnqueueOptions { Timeout = perEnqueue ? TimeSpan.FromSeconds(200) : null }, Ct);
        await node.RunUntilAsync(() => log.HasStarted(1) && node.Timers!.StartsOf(expected).Count == 1, "the handler started under its timeout");
        var run = log.Run(1);
        var claimedAt = node.Timers!.StartsOf(expected).Single();

        await node.AdvanceToAsync(claimedAt + expected - _oneMillisecond);
        run.Token.IsCancellationRequested.Should().BeFalse();
        node.Clock.Advance(_oneMillisecond);
        run.Token.IsCancellationRequested.Should().BeTrue($"the run has lasted the {expected} that wins");
    }

    [Theory]
    [Trait("Req", "REQ-187")]
    [Trait("Req", "REQ-138")]
    [InlineData(null)]
    [InlineData(5)]
    public async Task HandlerIgnoringItsToken_IsAbandonedOnlyOnceTheGracePeriodHasPassedSinceTheSignal(int? graceSeconds)
    {
        var grace = TimeSpan.FromSeconds(graceSeconds ?? 30);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, configuration: graceSeconds is null ? null : Grace(graceSeconds.Value));
        var id = Insert(store, 1, TimeoutBehaviour.IgnoresToken, _oneMinute);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var signal = JobNode.Start + _oneMinute;

            await node.AdvanceToAsync(signal);
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue();
            await Eventually.Async(() => node.Timers!.StartsOf(grace).Contains(signal), "the grace period started at the signal");
            await node.AdvanceToAsync(signal + grace - _oneMillisecond);
            await TimeoutTesting.SettleAsync();
            store.Inner.Job(id).State.Should().Be(JobState.Processing, $"the handler still has its {grace} grace period");
            node.Logged("HandlerAbandoned").Should().BeEmpty();

            node.Clock.Advance(_oneMillisecond);
            await Eventually.Async(() => store.Inner.Job(id).State == JobState.Failed, "the handler was abandoned");

            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Timeout);
            node.Logged("HandlerAbandoned").Should().ContainSingle().Which.Message.Should().Contain(JobTimeout.Format(grace));
            log.Run(1).HasEnded.Should().BeFalse("an abandoned handler keeps running in the process");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-187")]
    [Trait("Req", "REQ-138")]
    public async Task HandlerWhoseTokenCallbackBlocks_IsStillSignalledOnTime_AndAbandonedOnceTheGracePeriodHasPassed()
    {
        var grace = TimeSpan.FromSeconds(5);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, configuration: Grace(5));
        var id = Insert(store, 1, TimeoutBehaviour.BlocksInItsTokenCallback, _oneMinute);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var signal = JobNode.Start + _oneMinute;

            // Off the test's thread, because the clock runs due timer callbacks on the thread that moves it.
            await Task.Run(() => node.AdvanceToAsync(signal), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue();
            await Eventually.Async(() => node.Logged("JobTimeoutSignalled").Count == 1, "the signal was logged");
            await Eventually.Async(() => node.Timers!.StartsOf(grace).Contains(signal), "the grace period started at the signal");

            await Task.Run(() => node.AdvanceToAsync(signal + grace), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await Eventually.Async(() => store.Inner.Job(id).State == JobState.Failed, "the handler was abandoned");

            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Timeout);
            node.Logged("HandlerAbandoned").Should().ContainSingle();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-137")]
    [Trait("Req", "REQ-126")]
    public async Task SignalledRun_StaysProcessing_UnderTheSameClaim_WithItsLeaseStillRenewed()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log);
        var id = Insert(store, 1, TimeoutBehaviour.IgnoresToken, _oneMinute);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");

            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            log.Run(1).Token.IsCancellationRequested.Should().BeTrue();
            var renewals = store.RenewCalls;
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + TimeSpan.FromSeconds(25));
            await Eventually.Async(() => store.RenewCalls > renewals, "the lease was renewed after the signal");

            var job = store.Inner.Job(id);
            (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, node.Id, 1));
            job.LeaseExpiresAt.Should().BeAfter(storeClock.GetUtcNow(), "the heartbeat keeps renewing through the grace period");
            store.Inner.History(id).Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(1);
            node.Logged("LeaseRenewalRefused").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-137")]
    public async Task LaterAttempt_HasItsTimeoutCountedFromItsOwnClaim()
    {
        var timeout = TimeSpan.FromSeconds(100);
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log);
        var id = Insert(store, 1, TimeoutBehaviour.ThrowsWhenSignalled, timeout, maxAttempts: 2, retryDelays: [TimeSpan.Zero]);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => log.HasStarted(1), "attempt 1 started");

        await node.AdvanceToAsync(JobNode.Start + timeout);
        await node.RunUntilAsync(() => log.HasStarted(1, attempt: 2) && node.Timers!.StartsOf(timeout).Count == 2, "attempt 2 started");
        var secondClaim = node.Timers!.StartsOf(timeout)[1];
        var second = log.Run(1, attempt: 2);

        secondClaim.Should().BeAfter(JobNode.Start + timeout, "attempt 2 was claimed after attempt 1 timed out");
        second.Token.IsCancellationRequested.Should().BeFalse("attempt 2's run starts with a fresh timeout");
        await node.AdvanceToAsync(secondClaim + timeout - _oneMillisecond);
        second.Token.IsCancellationRequested.Should().BeFalse();
        node.Clock.Advance(_oneMillisecond);
        second.Token.IsCancellationRequested.Should().BeTrue();
        await Eventually.Async(() => store.Inner.Job(id).State == JobState.DeadLettered, "attempt 2 timed out too");
    }

    [Fact]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "INV-117")]
    public async Task AttemptOneOfFive_WhoseHandlerIgnoresItsToken_IsAbandoned_AndFailedWithReasonTimeout_WithRetryAtFromTheBackoff()
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(
            store,
            storeClock,
            log,
            b => b.AddObserver<FailureObserver>(events).Services.AddSingleton<IRetryPolicy>(policy),
            Grace(5));
        var id = Insert(store, 1, TimeoutBehaviour.IgnoresToken, _oneMinute);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");

            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(5)).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + TimeSpan.FromSeconds(5));
            await Eventually.Async(() => events.Of(id).Count == 1, "OnFailed was raised");

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Failed, 1, (string?)null));
            var failed = store.Inner.History(id)[^1];
            (failed.From, failed.To, failed.Reason, failed.Node).Should().Be((JobState.Processing, JobState.Failed, JobTransitionReason.Timeout, node.Id));
            (job.RetryAt!.Value - failed.At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(8)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(12));
            failed.Failure!.ExceptionType.Should().Be("System.TimeoutException", "nothing was thrown, so Bellhop records the timeout itself");
            failed.Failure.Message.Should().Contain(id.Value).And.Contain("00:01:00").And.Contain("00:00:05").And.Contain("abandoned");

            var asked = policy.Asked.Should().ContainSingle().Subject;
            (asked.JobId, asked.Attempt, asked.MaxAttempts).Should().Be((id, 1, 5));
            asked.Exception.Should().BeOfType<TimeoutException>().Which.InnerException.Should().BeNull();
            var heard = events.Of(id).Single();
            (heard.Event, heard.Job.Attempt, heard.Job.Node).Should().Be(("OnFailed", 1, node.Id));
            heard.Job.Exception.Should().BeSameAs(asked.Exception, "the policy and the observers see the same failure");
            events.States[$"OnFailed {id} 1"].Should().Be((JobState.Failed, 1));

            var abandoned = node.Logged("HandlerAbandoned").Should().ContainSingle().Subject;
            (abandoned.EventId.Id, abandoned.Level).Should().Be((2092, LogLevel.Warning));
            abandoned.Message.Should().Contain(id.Value).And.Contain("attempt 1 of 5").And.Contain(node.Id);
            node.Logged("JobRetryScheduled").Should().ContainSingle().Which.EventId.Id.Should().Be(2070);
            node.Logged("JobExecutionFailed").Should().BeEmpty("a timeout is not logged as the handler's failure");
            node.Logged("JobTimedOut").Should().BeEmpty("the handler threw nothing");
            log.Run(1).HasEnded.Should().BeFalse("an abandoned handler keeps running in the process");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "INV-106")]
    [InlineData(TimeoutBehaviour.IgnoresToken, false)]
    [InlineData(TimeoutBehaviour.IgnoresToken, true)]
    [InlineData(TimeoutBehaviour.BlocksIgnoringToken, false)]
    public async Task AbandonedHandler_HoldsNoClaim_SoTheNodeRunsTheNextAttempt_AndItsLateResultChangesNothing(TimeoutBehaviour behaviour, bool lateThrow)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, b => b.AddWorker(o => o.Concurrency = 1), Grace(5));
        var id = Insert(store, 1, behaviour, _oneMinute, maxAttempts: 2, retryDelays: [TimeSpan.Zero]);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "attempt 1 started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(5)).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + TimeSpan.FromSeconds(5));

            await node.RunUntilAsync(() => log.HasStarted(1, attempt: 2), "the node's one slot ran attempt 2");

            var first = log.Run(1);
            first.HasEnded.Should().BeFalse("attempt 2 runs while the abandoned handler of attempt 1 is still running");
            store.Inner.ClaimsHeldBy(node.Id, [id]).Should().Be(1, "only attempt 2 holds a claim");
            store.Inner.Job(id).Attempt.Should().Be(2);
            var history = store.Inner.History(id).Count;
            var writes = (store.CompletionCalls, store.FailureCalls);

            first.Release(lateThrow);
            await Eventually.Async(() => first.HasEnded, "the abandoned handler ended");
            await TimeoutTesting.SettleAsync();

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Processing, 2, node.Id), "the abandoned run's result is never written");
            store.Inner.History(id).Should().HaveCount(history);
            (store.CompletionCalls, store.FailureCalls).Should().Be(writes);
            node.Logged("JobExecutionFailed").Should().BeEmpty();
            node.Logged("JobSucceeded").Should().BeEmpty();

            log.Run(1, attempt: 2).Release();
            await Eventually.Async(() => store.Inner.Job(id).State == JobState.Succeeded, "attempt 2 succeeded");
            store.Inner.History(id).Select(t => t.Reason).Should().Equal(
                JobTransitionReason.Claimed,
                JobTransitionReason.Timeout,
                JobTransitionReason.Promoted,
                JobTransitionReason.Claimed,
                JobTransitionReason.Succeeded);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-138")]
    public async Task AbandonedHandler_CanStillReadItsSignalledToken_AfterTheNodeHasMovedOnToTheNextAttempt()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, b => b.AddWorker(o => o.Concurrency = 1), Grace(5));
        Insert(store, 1, TimeoutBehaviour.IgnoresToken, _oneMinute, maxAttempts: 2, retryDelays: [TimeSpan.Zero]);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "attempt 1 started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(5)).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + TimeSpan.FromSeconds(5));
            // The node's one slot comes back only once attempt 1's run has ended on the node's side.
            await node.RunUntilAsync(() => log.HasStarted(1, attempt: 2), "the node's one slot ran attempt 2");

            var token = log.Run(1).Token;

            log.Run(1).HasEnded.Should().BeFalse();
            FluentActions.Invoking(() => token.WaitHandle.WaitOne(0))
                .Should().NotThrow("the abandoned handler is still running and may still read its token")
                .Which.Should().BeTrue("its token stays signalled");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "INV-106")]
    public async Task NodeWithAnAbandonedHandlerStillRunning_Stops_WithoutWaitingForIt()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, configuration: Grace(5));
        var id = Insert(store, 1, TimeoutBehaviour.IgnoresToken, _oneMinute);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(5)).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + TimeSpan.FromSeconds(5));
            await Eventually.Async(() => store.Inner.Job(id).State == JobState.Failed, "the handler was abandoned");

            var stop = node.Host.StopAsync(Ct);

            await Eventually.Async(() => stop.IsCompleted, "the node stopped while the abandoned handler still runs");
            await stop;
            log.Run(1).HasEnded.Should().BeFalse("the stop did not wait for the abandoned handler");
            store.Inner.Job(id).State.Should().Be(JobState.Failed);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-117")]
    public async Task OperationCanceledThrownAfterTheSignal_FailsTheAttemptWithReasonTimeout_AtOnce_KeepingTheHandlersException()
    {
        var log = new TimeoutLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log, b => b.Services.AddSingleton<IRetryPolicy>(policy));
        var id = Insert(store, 1, TimeoutBehaviour.ThrowsWhenSignalled, _oneMinute);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => log.HasStarted(1), "the handler started");

        await node.AdvanceToAsync(JobNode.Start + _oneMinute);
        await Eventually.Async(() => store.Inner.Job(id).State == JobState.Failed, "the attempt failed within the grace period");

        var job = store.Inner.Job(id);
        var failed = store.Inner.History(id)[^1];
        (failed.Reason, failed.Node).Should().Be((JobTransitionReason.Timeout, node.Id));
        (job.RetryAt!.Value - failed.At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(8)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(12));
        failed.Failure!.ExceptionType.Should().Be("System.TimeoutException");
        failed.Failure.StackTrace.Should().Contain("OperationCanceledException").And.Contain(nameof(TimeoutJobHandler), "the handler's frames are kept");
        var asked = policy.Asked.Should().ContainSingle().Subject;
        asked.Exception.Should().BeOfType<TimeoutException>().Which.InnerException.Should().BeAssignableTo<OperationCanceledException>();

        var timedOut = node.Logged("JobTimedOut").Should().ContainSingle().Subject;
        (timedOut.EventId.Id, timedOut.Level).Should().Be((2091, LogLevel.Warning));
        timedOut.Message.Should().Contain(id.Value).And.Contain("attempt 1 of 5");
        timedOut.Exception.Should().BeAssignableTo<OperationCanceledException>();
        node.Logged("JobExecutionFailed").Should().BeEmpty("REQ-129 does not decide it");
        node.Logged("HandlerAbandoned").Should().BeEmpty("there is nothing to abandon");
        log.Run(1).HasEnded.Should().BeTrue();
    }

    [Theory]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    [InlineData(TimeoutBehaviour.ReturnsWhenSignalled, 1, JobState.Succeeded, JobTransitionReason.Succeeded)]
    [InlineData(TimeoutBehaviour.ThrowsOtherWhenSignalled, 1, JobState.Failed, JobTransitionReason.Failed)]
    [InlineData(TimeoutBehaviour.ThrowsOtherWhenSignalled, 5, JobState.DeadLettered, JobTransitionReason.AttemptsExhausted)]
    public async Task HandlerThatReturnsOrThrowsAnotherExceptionWithinTheGracePeriod_IsDecidedByTheOrdinaryRules(
        TimeoutBehaviour behaviour, int attempt, JobState state, JobTransitionReason reason)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(store, storeClock, log);
        var id = Insert(store, 1, behaviour, _oneMinute, attempt: attempt);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => log.HasStarted(1, attempt), "the handler started");

        await node.AdvanceToAsync(JobNode.Start + _oneMinute);
        await Eventually.Async(() => store.Inner.Job(id).State == state, $"the job is {state}");

        var ended = store.Inner.History(id)[^1];
        ended.Reason.Should().Be(reason, "the timeout rules do not decide a run that did not cancel");
        if (state != JobState.Succeeded)
        {
            ended.Failure!.ExceptionType.Should().Be("System.InvalidOperationException");
            node.Logged("JobExecutionFailed").Should().ContainSingle();
        }

        node.Logged("JobTimedOut").Should().BeEmpty();
        node.Logged("HandlerAbandoned").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-186")]
    [Trait("Req", "INV-128")]
    [InlineData(TimeoutBehaviour.IgnoresToken, true)]
    [InlineData(TimeoutBehaviour.IgnoresToken, false)]
    [InlineData(TimeoutBehaviour.ThrowsWhenSignalled, true)]
    [InlineData(TimeoutBehaviour.ThrowsWhenSignalled, false)]
    public async Task TimedOutLastAttempt_OrOneThePolicyDeclines_IsDeadLetteredWithReasonTimeout(TimeoutBehaviour behaviour, bool lastAttempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => false);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Create(
            store,
            storeClock,
            log,
            b => b.AddObserver<FailureObserver>(events).Services.AddSingleton<IRetryPolicy>(policy),
            Grace(5));
        var attempt = lastAttempt ? 5 : 2;
        var id = Insert(store, 1, behaviour, _oneMinute, attempt: attempt);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, attempt), "the handler started");

            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            if (behaviour == TimeoutBehaviour.IgnoresToken)
            {
                await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(5)).Count > 0, "the grace period started");
                await node.AdvanceToAsync(JobNode.Start + _oneMinute + TimeSpan.FromSeconds(5));
            }

            await Eventually.Async(() => events.Of(id).Count == 1, "OnDeadLettered was raised");

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.DeadLettered, attempt, (DateTimeOffset?)null));
            var ended = store.Inner.History(id)[^1];
            (ended.From, ended.Reason, ended.Failure!.ExceptionType).Should().Be((JobState.Processing, JobTransitionReason.Timeout, "System.TimeoutException"));
            policy.Asked.Should().HaveCount(lastAttempt ? 0 : 1, "the policy is asked only while attempts remain");
            var heard = events.Of(id).Single();
            (heard.Event, heard.Job.Attempt).Should().Be(("OnDeadLettered", attempt));
            heard.Job.Exception.Should().BeOfType<TimeoutException>();
            var deadLettered = node.Logged("JobDeadLettered").Should().ContainSingle().Subject;
            (deadLettered.EventId.Id, deadLettered.Level).Should().Be((2071, LogLevel.Error));
            deadLettered.Message.Should().Contain(id.Value).And.Contain($"attempt {attempt} of 5").And.Contain(nameof(JobTransitionReason.Timeout));
            node.Logged("HandlerAbandoned").Should().HaveCount(behaviour == TimeoutBehaviour.IgnoresToken ? 1 : 0);

            var history = store.Inner.History(id).Count;
            log.Run(1, attempt).Release(fail: true);
            await Eventually.Async(() => log.Run(1, attempt).HasEnded, "the handler ended");
            await TimeoutTesting.SettleAsync();
            store.Inner.Job(id).State.Should().Be(JobState.DeadLettered, "a late result changes nothing");
            store.Inner.History(id).Should().HaveCount(history);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-186")]
    [Trait("Req", "INV-106")]
    public async Task Property_EachRunIsDecidedByExactlyOneOfTheSuccessFailureAndTimeoutRules_WithThatRulesOutcome()
    {
        TimeoutBehaviour[] behaviours =
        [
            TimeoutBehaviour.Returns,
            TimeoutBehaviour.IgnoresToken,
            TimeoutBehaviour.ThrowsWhenSignalled,
            TimeoutBehaviour.ReturnsWhenSignalled,
            TimeoutBehaviour.ThrowsOtherWhenSignalled,
        ];
        await RandomCases.ForAllAsync(4, async random =>
        {
            // A store whose clock stands still, so no retryAt passes and each job's first run is the only one.
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var cases = new Dictionary<JobId, (int Number, TimeoutBehaviour Behaviour, TimeSpan Timeout, int Attempt, int MaxAttempts, bool Allows)>();
            for (var n = 0; n < 10; n++)
            {
                var behaviour = random.Pick(behaviours);
                var timeout = TimeSpan.FromSeconds(random.Next(30, 300));
                var maxAttempts = random.Next(1, 5);
                var attempt = random.Next(1, maxAttempts + 1);
                var id = store.InsertTimeoutJob(n, behaviour, timeout, maxAttempts, attempt);
                cases[id] = (n, behaviour, timeout, attempt, maxAttempts, random.Chance());
            }

            var log = new TimeoutLog();
            var policy = new ScriptedRetryPolicy(context => cases[context.JobId].Allows);
            await using var node = JobNode.Create(
                store,
                worker: true,
                configure: b => b.AddTimeoutJobs(log).AddWorker(o => o.Concurrency = cases.Count).Services.AddSingleton<IRetryPolicy>(policy));
            try
            {
                await node.Host.StartAsync(Ct);
                await node.RunUntilAsync(
                    () => cases.Keys.All(id => store.Job(id).State is JobState.Succeeded or JobState.Failed or JobState.DeadLettered),
                    "every job's run ended",
                    TimeSpan.FromSeconds(5));

                store.ClaimsHeldBy(node.Id, cases.Keys).Should().Be(0, "an abandoned handler holds no claim");
                foreach (var (id, c) in cases)
                {
                    var timedOut = c.Behaviour is TimeoutBehaviour.IgnoresToken or TimeoutBehaviour.ThrowsWhenSignalled;
                    var failed = timedOut || c.Behaviour == TimeoutBehaviour.ThrowsOtherWhenSignalled;
                    var retried = failed && c.Attempt < c.MaxAttempts && c.Allows;
                    var expected = (failed, timedOut, retried, c.Attempt >= c.MaxAttempts) switch
                    {
                        (false, _, _, _) => JobTransitionReason.Succeeded,
                        (_, true, _, _) => JobTransitionReason.Timeout,
                        (_, _, true, _) => JobTransitionReason.Failed,
                        (_, _, _, true) => JobTransitionReason.AttemptsExhausted,
                        _ => JobTransitionReason.RetryDeclined,
                    };
                    var state = !failed ? JobState.Succeeded : retried ? JobState.Failed : JobState.DeadLettered;

                    var job = store.Job(id);
                    (job.State, job.RetryAt is not null).Should().Be((state, retried), $"{c}");
                    var ends = store.History(id).Where(t => t.From == JobState.Processing).ToList();
                    ends.Should().ContainSingle($"one rule decides the run of {c}").Which.Reason.Should().Be(expected, $"{c}");
                    policy.Asked.Count(a => a.JobId == id).Should().Be(failed && c.Attempt < c.MaxAttempts ? 1 : 0, $"{c}");
                    log.Run(c.Number, c.Attempt).HasEnded.Should().Be(c.Behaviour != TimeoutBehaviour.IgnoresToken, $"{c}");
                }

                node.Logged("HandlerAbandoned").Should().HaveCount(cases.Values.Count(c => c.Behaviour == TimeoutBehaviour.IgnoresToken));
                node.Logged("JobTimedOut").Should().HaveCount(cases.Values.Count(c => c.Behaviour == TimeoutBehaviour.ThrowsWhenSignalled));
            }
            finally
            {
                log.ReleaseAll();
            }
        });
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [InlineData(0L)]
    [InlineData(-10_000L)] // Timeout.InfiniteTimeSpan
    [InlineData(25_920_000_000_001L)]
    public async Task TimeoutStoredInvalidByAnotherWriter_IsLogged_AndDefaultJobTimeoutIsUsed(long storedTicks)
    {
        var log = new TimeoutLog();
        var storeClock = new FollowingClock();
        var store = new ObservedStore(new InMemoryJobStore(storeClock)) { CorruptTimeout = TimeSpan.FromTicks(storedTicks) };
        await using var node = Create(store, storeClock, log, b => b.Configure(o => o.DefaultJobTimeout = TimeSpan.FromMinutes(2)));
        var id = Insert(store, 1, TimeoutBehaviour.ReturnsWhenSignalled, _oneMinute);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => log.HasStarted(1), "the handler started");

        var entry = node.Logged("StoredTimeoutInvalid").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level).Should().Be((2093, LogLevel.Warning));
        entry.Message.Should().Contain(id.Value).And.Contain("00:02:00");
        await node.AdvanceToAsync(JobNode.Start + TimeSpan.FromMinutes(2) - _oneMillisecond);
        log.Run(1).Token.IsCancellationRequested.Should().BeFalse();
        node.Clock.Advance(_oneMillisecond);
        log.Run(1).Token.IsCancellationRequested.Should().BeTrue();
    }

    private static JobNode Create(
        ObservedStore store,
        FollowingClock storeClock,
        TimeoutLog log,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null)
    {
        var node = JobNode.Create(
            store,
            worker: true,
            configure: b =>
            {
                b.AddTimeoutJobs(log);
                configure?.Invoke(b);
            },
            configuration: configuration,
            recordTimers: true);
        storeClock.Source = node.Clock;
        return node;
    }

    /// <summary>A timeout job stored before the node starts, so the worker claims it as it starts, at JobNode.Start.</summary>
    private static JobId Insert(
        ObservedStore store,
        int number,
        TimeoutBehaviour behaviour,
        TimeSpan timeout,
        int maxAttempts = 5,
        int attempt = 1,
        IReadOnlyList<TimeSpan>? retryDelays = null) =>
        ((InMemoryJobStore)store.Inner).InsertTimeoutJob(number, behaviour, timeout, maxAttempts, attempt, retryDelays);

    private static Dictionary<string, string?> Grace(int seconds) =>
        new() { ["Bellhop:TimeoutGracePeriod"] = TimeSpan.FromSeconds(seconds).ToString("c", System.Globalization.CultureInfo.InvariantCulture) };
}
