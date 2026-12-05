using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// How a run whose job's cancellation was requested ends: cancelled when its handler throws OperationCanceledException,
/// and when it would otherwise be retried or fail for its timeout; succeeded on a normal return; dead-lettered by a
/// failure that dead-letters. Worker hosts over the in-memory store, with fake clocks the tests move to the tick.
/// </summary>
public sealed class CancellationTests
{
    private static readonly TimeSpan _oneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _fiveSeconds = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "INV-116")]
    [InlineData(1)]
    [InlineData(5)]
    public async Task RequestedRun_WhoseHandlerThrowsOperationCanceled_IsCancelled_AtAnyAttempt_AndNeverRetried(int attempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events, policy);
        var id = store.Insert(1, TimeoutBehaviour.ThrowsWhenSignalled, maxAttempts: 5, attempt: attempt);
        try
        {
            await StartedAsync(node, log, attempt);

            (await node.Client.CancelAsync(id, Ct)).Should().Be(JobState.Processing);
            await node.RunUntilAsync(() => events.Of(id).Count == 1, "OnCancelled was raised");

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner, job.RetryAt).Should().Be((JobState.Cancelled, attempt, (string?)null, (DateTimeOffset?)null));
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.Failure).Should().Be(
                (JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, node.Id, (JobFailure?)null));
            var heard = events.Of(id).Single();
            (heard.Event, heard.Job.Node, heard.Job.Attempt, heard.Job.Exception).Should().Be(("OnCancelled", node.Id, attempt, (Exception?)null));
            events.States[$"OnCancelled {id} {attempt}"].Should().Be((JobState.Cancelled, attempt), "the event comes after the write committed");
            var done = node.Logged("RequestedCancellationDone").Should().ContainSingle().Subject;
            (done.EventId.Id, done.Level, done.Value("JobId")).Should().Be((2078, LogLevel.Information, (object?)id));
            policy.Asked.Should().BeEmpty("a cancelled job is never retried, so the policy is not asked");
            store.FailureCalls.Should().Be(0);
            node.Logged("JobExecutionFailed").Should().BeEmpty("honouring the token is not a failure");

            node.Clock.Advance(TimeSpan.FromHours(2));
            await node.RunPromotionAsync();
            log.HasStarted(1, attempt + 1).Should().BeFalse("the job never runs again");
            store.Inner.Job(id).State.Should().Be(JobState.Cancelled);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-135")]
    public async Task RequestedRun_WhoseHandlerReturnsNormally_Succeeds()
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events);
        var id = store.Insert(1, TimeoutBehaviour.ReturnsWhenSignalled);
        try
        {
            await StartedAsync(node, log);

            await node.Client.CancelAsync(id, Ct);
            await node.RunUntilAsync(() => events.Of(id).Count == 1, "the run ended");

            var job = store.Inner.Job(id);
            (job.State, job.CancellationRequested).Should().Be((JobState.Succeeded, true), "the work was done");
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Succeeded);
            events.Of(id).Single().Event.Should().Be("OnSucceeded");
            node.Logged("RequestedCancellationDone").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-117")]
    public async Task RequestedRun_WhoseHandlerThrowsAFailureThatWouldBeRetried_IsCancelled_WithThatFailure_NotFailed()
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events, policy);
        var id = store.Insert(1, TimeoutBehaviour.ThrowsOtherWhenSignalled, maxAttempts: 5);
        try
        {
            await StartedAsync(node, log);

            await node.Client.CancelAsync(id, Ct);
            await node.RunUntilAsync(() => events.Of(id).Count == 1, "the run ended");

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.Cancelled, 1, (DateTimeOffset?)null));
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.Reason, cancelled.Failure!.ExceptionType).Should().Be(
                (JobState.Processing, JobTransitionReason.Cancelled, "System.InvalidOperationException"), "the attempt keeps how it failed");
            var heard = events.Of(id).Single();
            heard.Event.Should().Be("OnCancelled");
            heard.Job.Exception.Should().BeOfType<InvalidOperationException>().Which.Should().BeSameAs(policy.Asked.Single().Exception);
            node.Logged("JobExecutionFailed").Should().ContainSingle("the handler's failure is still logged");
            store.FailureCalls.Should().Be(0, "the node knew of the request, so it wrote the cancel directly");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-190")]
    [InlineData(TimeoutBehaviour.ThrowsOtherWhenSignalled, 5, true, JobTransitionReason.AttemptsExhausted)]
    [InlineData(TimeoutBehaviour.ThrowsOtherWhenSignalled, 1, false, JobTransitionReason.RetryDeclined)]
    [InlineData(TimeoutBehaviour.ThrowsPermanentWhenSignalled, 1, true, JobTransitionReason.PermanentFailure)]
    public async Task RequestedRun_WhoseFailureDeadLetters_IsDeadLettered_NotCancelled(
        TimeoutBehaviour behaviour, int attempt, bool allows, JobTransitionReason reason)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events, new ScriptedRetryPolicy(_ => allows));
        var id = store.Insert(1, behaviour, maxAttempts: 5, attempt: attempt);
        try
        {
            await StartedAsync(node, log, attempt);

            await node.Client.CancelAsync(id, Ct);
            await node.RunUntilAsync(() => events.Of(id).Count == 1, "the run ended");

            var job = store.Inner.Job(id);
            (job.State, job.CancellationRequested).Should().Be((JobState.DeadLettered, true), "a request stops the next attempt, it does not rewrite this one");
            store.Inner.History(id)[^1].Reason.Should().Be(reason);
            events.Of(id).Single().Event.Should().Be("OnDeadLettered");
            node.Logged("RequestedCancellationDone").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-186")]
    [Trait("Req", "REQ-191")]
    [InlineData(1)]
    [InlineData(5)]
    public async Task RequestedRun_WhoseHandlerIsStillRunningTimeoutGracePeriodAfterItsTimeout_IsAbandonedAndCancelled_NotFailedForTheTimeout(int attempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events, policy, Grace(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, _oneMinute, maxAttempts: 5, attempt: attempt);
        try
        {
            await StartedAsync(node, log, attempt);
            await node.Client.CancelAsync(id, Ct);
            await node.RunUntilAsync(() => node.Logged("JobCancellationSignalled").Count == 1, "the node signalled the handler");

            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(_fiveSeconds).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + _fiveSeconds);
            await Eventually.Async(() => events.Of(id).Count == 1, "OnCancelled was raised");

            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((JobState.Cancelled, attempt));
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.Reason).Should().Be((JobState.Processing, JobTransitionReason.Cancelled));
            cancelled.Failure!.ExceptionType.Should().Be("System.TimeoutException", "the attempt still records that it timed out");
            store.Inner.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Timeout);
            events.Of(id).Single().Job.Exception.Should().BeOfType<TimeoutException>();
            policy.Asked.Should().BeEmpty();
            node.Logged("HandlerAbandoned").Should().ContainSingle().Which.Message.Should().Contain(id.Value);
            store.Inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(AttemptDetachment.Abandoned);
            log.Run(1, attempt).HasEnded.Should().BeFalse("the abandoned handler keeps running");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-186")]
    [InlineData(1)]
    [InlineData(5)]
    public async Task RequestedRun_WhoseHandlerThrowsOperationCanceledAfterItsTimeoutSignalled_IsCancelled_NotFailedForTheTimeout(int attempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events, configuration: Grace(30));
        var id = store.Insert(1, TimeoutBehaviour.HonoursItsTokenOnRelease, _oneMinute, maxAttempts: 5, attempt: attempt);
        try
        {
            await StartedAsync(node, log, attempt);
            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            log.Run(1, attempt).Token.IsCancellationRequested.Should().BeTrue("the timeout signalled the token first");

            await node.Client.CancelAsync(id, Ct);
            await node.RunUntilAsync(() => node.Logged("JobCancellationSignalled").Count == 1, "the node read the request");
            log.Run(1, attempt).Release();
            await Eventually.Async(() => events.Of(id).Count == 1, "the run ended");

            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Failure).Should().Be(
                (JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, (JobFailure?)null));
            events.Of(id).Single().Event.Should().Be("OnCancelled");
            node.Logged("JobTimedOut").Should().BeEmpty("a requested cancellation is never failed or dead-lettered for its timeout");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-186")]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 5)]
    public async Task RunThatWouldBeRetriedOrFailForItsTimeout_AfterARequestItsNodeNeverRead_IsCancelled_WhenTheStoreRefusesTheFailure(
        bool timesOut, int attempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = Worker(store, storeClock, log, events, new ScriptedRetryPolicy(_ => true), Grace(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, timesOut ? _oneMinute : ShutdownTesting.NoTimeout, maxAttempts: 5, attempt: attempt);
        var failureWrites = new ConcurrentQueue<JobTransitionReason>();
        store.OnFailure = (_, _, reason) => failureWrites.Enqueue(reason);
        try
        {
            await StartedAsync(node, log, attempt);
            store.CancellationReadFailure = new IOException("the node cannot read its requests");
            (await node.Client.CancelAsync(id, Ct)).Should().Be(JobState.Processing);

            if (timesOut)
            {
                await node.AdvanceToAsync(JobNode.Start + _oneMinute);
                await Eventually.Async(() => node.Timers!.StartsOf(_fiveSeconds).Count > 0, "the grace period started");
                await node.AdvanceToAsync(JobNode.Start + _oneMinute + _fiveSeconds);
            }
            else
            {
                log.Run(1, attempt).Release(fail: true);
            }

            await Eventually.Async(() => events.Of(id).Count == 1, "the run ended");

            log.Run(1, attempt).Token.IsCancellationRequested.Should().Be(timesOut, "only the timeout signalled the token; the request was never read");
            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.Cancelled, attempt, (DateTimeOffset?)null));
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.Reason, cancelled.Node).Should().Be((JobState.Processing, JobTransitionReason.Cancelled, node.Id));
            cancelled.Failure!.ExceptionType.Should().Be(timesOut ? "System.TimeoutException" : "System.InvalidOperationException");
            failureWrites.Should().Equal([timesOut ? JobTransitionReason.Timeout : JobTransitionReason.Failed], "the node first tried the failure it would have written without the request");
            var heard = events.Of(id).Single();
            heard.Event.Should().Be("OnCancelled");
            heard.Job.Exception.Should().NotBeNull();
            node.Logged("RequestedCancellationDone").Should().ContainSingle();
            node.Logged("JobCompletionRefused").Should().BeEmpty("the cancel landed");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-186")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-191")]
    public async Task Property_EachRunIsDecidedByExactlyOneRule_AndARequestedJobNeverLeavesProcessingForEnqueuedOrFailed()
    {
        TimeoutBehaviour[] behaviours =
        [
            TimeoutBehaviour.Returns,
            TimeoutBehaviour.IgnoresToken,
            TimeoutBehaviour.ThrowsWhenSignalled,
            TimeoutBehaviour.ReturnsWhenSignalled,
            TimeoutBehaviour.ThrowsOtherWhenSignalled,
            TimeoutBehaviour.ThrowsPermanentWhenSignalled,
        ];
        await RandomCases.ForAllAsync(4, async random =>
        {
            // A store whose clock stands still, so no retryAt passes and no lease ends: each job's first run is the only one.
            var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
            var inner = (InMemoryJobStore)store.Inner;
            var cases = new Dictionary<JobId, Case>();
            for (var n = 0; n < 12; n++)
            {
                var requested = random.Chance();
                var timesOut = random.Chance();

                // A handler that reacts to a shutdown signal races the node's check of it; ShutdownReleaseTests holds those apart.
                var behaviour = requested || timesOut ? random.Pick(behaviours) : random.Pick<TimeoutBehaviour>([TimeoutBehaviour.Returns, TimeoutBehaviour.IgnoresToken]);
                var maxAttempts = random.Next(1, 5);
                var attempt = random.Next(1, maxAttempts + 1);
                var timeout = timesOut ? TimeSpan.FromSeconds(random.Next(60, 120)) : ShutdownTesting.NoTimeout;
                var id = inner.InsertTimeoutJob(n, behaviour, timeout, maxAttempts, attempt);
                cases[id] = new Case(n, behaviour, requested, timesOut, attempt, maxAttempts, random.Chance(), timeout);
            }

            var log = new TimeoutLog();
            var policy = new ScriptedRetryPolicy(context => cases[context.JobId].Allows);
            await using var node = ShutdownTesting.CreateWorker(
                store,
                log,
                configure: b => b.AddWorker(o => o.Concurrency = cases.Count).Services.AddSingleton<IRetryPolicy>(policy),
                configuration: new Dictionary<string, string?>(Grace(5)) { ["Bellhop:ShutdownTimeout"] = "00:00:05" });
            try
            {
                await node.Host.StartAsync(Ct);
                await Eventually.Async(() => cases.Values.All(c => log.HasStarted(c.Number, c.Attempt)), "every handler started");
                foreach (var (id, _) in cases.Where(c => c.Value.Requested))
                {
                    await node.Client.CancelAsync(id, Ct);
                }

                await node.RunUntilAsync(
                    () => cases.Where(c => c.Value.Requested).All(c => inner.Job(c.Key).State != JobState.Processing || log.Run(c.Value.Number, c.Value.Attempt).Token.IsCancellationRequested),
                    "the node signalled every requested run");

                // A handler that reacts to its timeout's signal ends in real time. Moving the clock past the grace period
                // before it has would abandon it, and the timeout would decide its run instead of how the handler ended.
                foreach (var timeout in cases.Values.Where(c => c.TimesOut).Select(c => c.Timeout).Distinct().Order())
                {
                    await node.AdvanceToAsync(JobNode.Start + timeout);
                    await Eventually.Async(
                        () => cases.Where(c => c.Value.TimesOut && c.Value.Timeout == timeout && c.Value.Behaviour != TimeoutBehaviour.IgnoresToken)
                            .All(c => inner.Job(c.Key).State != JobState.Processing),
                        $"every handler that reacts to its signal ended after its timeout of {timeout}");
                }

                await node.AdvanceToAsync(JobNode.Start + TimeSpan.FromSeconds(125));
                await node.RunUntilAsync(
                    () => cases.Where(c => !c.Value.AtShutdown).All(c => inner.Job(c.Key).State != JobState.Processing),
                    "every run not left to the shutdown ended");
                var (stop, stoppedAt) = await node.BeginStopAsync();
                await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
                await stop.StoppedAsync();

                foreach (var (id, c) in cases)
                {
                    var (state, reason) = c.Expected;
                    var ends = inner.History(id).Where(t => t.From == JobState.Processing).ToList();
                    ends.Should().ContainSingle($"one rule decides the run of {c}");
                    (ends[0].To, ends[0].Reason).Should().Be((state, reason), $"{c}");
                    inner.Job(id).State.Should().Be(state, $"{c}");
                    if (c.Requested && c.Behaviour != TimeoutBehaviour.Returns)
                    {
                        ends[0].To.Should().NotBe(JobState.Enqueued, $"{c}").And.NotBe(JobState.Failed, $"{c}");
                    }

                    var claim = inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed);
                    claim.Detachment.Should().Be(c.Behaviour == TimeoutBehaviour.IgnoresToken ? AttemptDetachment.Abandoned : null, $"{c}");
                    policy.Asked.Count(a => a.JobId == id).Should().Be(c.PolicyAsked ? 1 : 0, $"{c}");
                }

                node.Logged("HandlerAbandoned").Should().HaveCount(cases.Values.Count(c => c.Behaviour == TimeoutBehaviour.IgnoresToken && c.TimesOut));
                node.Logged("HandlerAbandonedAtShutdown").Should().HaveCount(cases.Values.Count(c => c.AtShutdown));
                node.Logged("HandlerLostLease").Should().BeEmpty();
                node.Logged("JobRunFailed").Should().BeEmpty();
            }
            finally
            {
                log.ReleaseAll();
            }
        });
    }

    private static JobNode Worker(
        ObservedStore store,
        FollowingClock storeClock,
        TimeoutLog log,
        EventLog events,
        ScriptedRetryPolicy? policy = null,
        IDictionary<string, string?>? configuration = null) =>
        ShutdownTesting.CreateWorker(
            store,
            log,
            storeClock,
            b =>
            {
                b.AddObserver<FailureObserver>(events);
                if (policy is not null)
                {
                    b.Services.AddSingleton<IRetryPolicy>(policy);
                }
            },
            configuration);

    private static async Task StartedAsync(JobNode node, TimeoutLog log, int attempt = 1)
    {
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => log.HasStarted(1, attempt), "the handler started");
    }

    private static Dictionary<string, string?> Grace(int seconds) =>
        new() { ["Bellhop:TimeoutGracePeriod"] = TimeSpan.FromSeconds(seconds).ToString("c", CultureInfo.InvariantCulture) };

    /// <summary>One job of the property: how its handler behaves, whether its cancellation is requested and whether it times out.</summary>
    private sealed record Case(
        int Number, TimeoutBehaviour Behaviour, bool Requested, bool TimesOut, int Attempt, int MaxAttempts, bool Allows, TimeSpan Timeout)
    {
        private bool Last => Attempt >= MaxAttempts;

        /// <summary>Whether the handler is still running when the node's shutdown check is made.</summary>
        public bool AtShutdown => Behaviour == TimeoutBehaviour.IgnoresToken && !TimesOut;

        public bool PolicyAsked => !Last && Behaviour switch
        {
            TimeoutBehaviour.ThrowsOtherWhenSignalled => true,
            TimeoutBehaviour.ThrowsWhenSignalled or TimeoutBehaviour.IgnoresToken => !Requested && TimesOut,
            _ => false,
        };

        /// <summary>The state and reason of the one transition that ends the run, by the rule that decides it.</summary>
        public (JobState State, JobTransitionReason Reason) Expected => Behaviour switch
        {
            TimeoutBehaviour.Returns or TimeoutBehaviour.ReturnsWhenSignalled => (JobState.Succeeded, JobTransitionReason.Succeeded),
            TimeoutBehaviour.ThrowsPermanentWhenSignalled => (JobState.DeadLettered, JobTransitionReason.PermanentFailure),
            TimeoutBehaviour.ThrowsWhenSignalled when Requested => (JobState.Cancelled, JobTransitionReason.Cancelled),
            TimeoutBehaviour.ThrowsWhenSignalled or TimeoutBehaviour.IgnoresToken when !Requested && TimesOut => Retried
                ? (JobState.Failed, JobTransitionReason.Timeout)
                : (JobState.DeadLettered, JobTransitionReason.Timeout),
            TimeoutBehaviour.IgnoresToken when Requested => (JobState.Cancelled, JobTransitionReason.Cancelled),
            TimeoutBehaviour.IgnoresToken => (JobState.Enqueued, JobTransitionReason.Shutdown),
            TimeoutBehaviour.ThrowsOtherWhenSignalled when Retried => Requested
                ? (JobState.Cancelled, JobTransitionReason.Cancelled)
                : (JobState.Failed, JobTransitionReason.Failed),
            TimeoutBehaviour.ThrowsOtherWhenSignalled => (JobState.DeadLettered, Last ? JobTransitionReason.AttemptsExhausted : JobTransitionReason.RetryDeclined),
            _ => throw new InvalidOperationException($"No rule for {this}."),
        };

        private bool Retried => !Last && Allows;
    }
}
