using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// The draining node's shutdown check of a job whose cancellation was requested: a handler still running, or one that
/// threw OperationCanceledException for the shutdown, has its job cancelled rather than handed back, and the node stops
/// once that write was attempted. A request made after the check is not part of the shutdown. Worker hosts over the
/// in-memory store, with fake clocks the tests move to the tick.
/// </summary>
public sealed class ShutdownCancellationTests
{
    private static readonly TimeSpan _fiveSeconds = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _tenSeconds = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>When the request lands, relative to the node's shutdown check and the release that check makes.</summary>
    public enum CancelAt
    {
        BeforeTheCheck,
        BetweenTheCheckAndTheRelease,
        AfterTheRelease,
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-169")]
    [InlineData(1, false)]
    [InlineData(5, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    public async Task RequestedJob_WhoseHandlerIsStillRunningAtTheCheck_IsAbandonedAndCancelled_AndTheNodeStopsOnlyOnceThatWriteWasAttempted(
        int attempt, bool timedOut)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(
            store, log, storeClock, b => b.AddObserver<RecordingObserver>(events), ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, timedOut ? _tenSeconds : null, maxAttempts: 5, attempt: attempt);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, attempt), "the handler started");
            await node.Client.CancelAsync(id, Ct);
            await node.RunUntilAsync(() => node.Logged("JobCancellationSignalled").Count == 1, "the node signalled the handler");
            if (timedOut)
            {
                await node.AdvanceToAsync(JobNode.Start + _tenSeconds);
                await Eventually.Async(() => node.Logged("JobTimeoutSignalled").Count == 1, "the run timed out");
            }

            store.HoldOutcome = hold.Task;
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await Eventually.Async(() => store.HeldOutcomes == 1, "the node began to cancel the job");
            await TimeoutTesting.SettleAsync();

            stop.IsCompleted.Should().BeFalse("the node does not stop before the cancellation was attempted");
            hold.SetResult();
            await stop.StoppedAsync();

            node.Host.Node().State.Should().Be(NodeState.Stopped);
            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Cancelled, attempt, (string?)null), "the attempt counts, unlike a release");
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.Failure).Should().Be(
                (JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, node.Id, (JobFailure?)null));
            store.Inner.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Shutdown || t.Reason == JobTransitionReason.Timeout);
            store.Inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(AttemptDetachment.Abandoned);
            store.ReleaseCalls.Should().Be(0);
            var abandoned = node.Logged("HandlerAbandonedAtShutdown").Should().ContainSingle().Subject;
            (abandoned.EventId.Id, abandoned.Level, abandoned.Value("JobId"), abandoned.Value("Attempt"), abandoned.Value("Node"), abandoned.Value("Outcome"))
                .Should().Be((2088, LogLevel.Warning, (object?)id, (object?)attempt, (object?)node.Id, (object?)"cancelled"));
            node.Logged("RequestedCancellationDone").Should().ContainSingle();
            node.Logged("TimedOutJobLeftAtShutdown").Should().BeEmpty("a timed-out run with a request is cancelled, not left on its timeout path");
            events.Of(id).Where(e => e.Event == "OnCancelled").Should().ContainSingle().Which.Job.Node.Should().Be(node.Id);
            log.Run(1, attempt).HasEnded.Should().BeFalse("the node stops without waiting for the abandoned handler");
        }
        finally
        {
            hold.TrySetResult();
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-191")]
    [InlineData(TimeoutBehaviour.IgnoresToken)]
    [InlineData(TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds)]
    public async Task RequestTheNodeHadNotReadYet_IsReadByTheCheck_AndTheJobIsCancelled_NotHandedBack(TimeoutBehaviour behaviour)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var configuration = ShutdownTesting.ShutdownTimeout(5);
        configuration["Bellhop:PollInterval"] = "00:01:00";
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: configuration);
        var id = store.Insert(1, behaviour);
        var stillRunning = behaviour == TimeoutBehaviour.IgnoresToken;
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1) && (stillRunning || log.Run(1).IsHoldingTheSignal), "the handler started");
            await node.Client.CancelAsync(id, Ct);
            var (stop, stoppedAt) = await node.BeginStopAsync();

            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            if (!stillRunning)
            {
                // The handler has thrown for the shutdown before the node checks its run.
                await Eventually.Async(() => log.Run(1).HasEnded, "the handler threw for the shutdown");
                await TimeoutTesting.SettleAsync();
                log.Run(1).Release();
            }

            await stop.StoppedAsync();

            store.CancellationReads.Should().Be(1, "the watch never came round; the check read the request");
            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((JobState.Cancelled, 1));
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Cancelled);
            store.ReleaseCalls.Should().Be(0);
            node.Logged("JobCancellationSignalled").Should().BeEmpty("the shutdown had already signalled the token");
            store.Inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment
                .Should().Be(stillRunning ? AttemptDetachment.Abandoned : null, "only a handler still running is abandoned");
            node.Logged("HandlerAbandonedAtShutdown").Should().HaveCount(stillRunning ? 1 : 0);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-138")]
    public async Task RequestMadeAfterTheCheck_IsNotPartOfTheShutdown_AndTheJobEndsCancelledByItsHandlersOutcome()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var configuration = ShutdownTesting.ShutdownTimeout(5);
        configuration["Bellhop:TimeoutGracePeriod"] = TimeSpan.FromSeconds(30).ToString("c", CultureInfo.InvariantCulture);
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: configuration);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, _tenSeconds);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            await node.AdvanceToAsync(JobNode.Start + _tenSeconds);
            await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(30)).Count > 0, "the grace period started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();
            node.Logged("TimedOutJobLeftAtShutdown").Should().ContainSingle("the check found a timed-out run with no request");
            node.Clock.GetUtcNow().Should().BeBefore(JobNode.Start + _tenSeconds + TimeSpan.FromSeconds(30), "the node did not wait for it");

            (await store.Inner.CancelJobAsync(id, "operator", Ct))!.Job.State.Should().Be(JobState.Processing);
            await node.AdvanceToAsync(JobNode.Start + _tenSeconds + TimeSpan.FromSeconds(30));
            await Eventually.Async(() => store.Inner.Job(id).State != JobState.Processing, "the abandoned run wrote its outcome");

            var job = store.Inner.Job(id);
            (job.State, job.Attempt).Should().Be((JobState.Cancelled, 1), "a requested job is never failed for its timeout");
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.Reason, cancelled.Failure!.ExceptionType).Should().Be((JobTransitionReason.Cancelled, "System.TimeoutException"));
            store.Inner.History(id).Should().NotContain(t => t.To == JobState.Enqueued || t.To == JobState.Failed);
            store.ReleaseCalls.Should().Be(0);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-132")]
    [InlineData(CancelAt.BeforeTheCheck)]
    [InlineData(CancelAt.BetweenTheCheckAndTheRelease)]
    [InlineData(CancelAt.AfterTheRelease)]
    public async Task CancelRacingTheShutdownCheck_EndsCancelled_AndTheJobNeverRunsAgain(CancelAt cancelAt)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var a = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await a.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "node A started the handler");
            if (cancelAt == CancelAt.BetweenTheCheckAndTheRelease)
            {
                store.HoldRelease = hold.Task;
            }

            var (stop, stoppedAt) = await a.BeginStopAsync();
            if (cancelAt == CancelAt.BeforeTheCheck)
            {
                await store.Inner.CancelJobAsync(id, "operator", Ct);
            }

            await a.AdvanceToAsync(stoppedAt + _fiveSeconds);
            if (cancelAt == CancelAt.BetweenTheCheckAndTheRelease)
            {
                await Eventually.Async(() => store.HeldReleases == 1, "node A began to hand the job back");
                await store.Inner.CancelJobAsync(id, "operator", Ct);
                hold.SetResult();
            }

            await stop.StoppedAsync();
            if (cancelAt == CancelAt.AfterTheRelease)
            {
                store.Inner.Job(id).State.Should().Be(JobState.Enqueued);
                await store.Inner.CancelJobAsync(id, "operator", Ct);
            }

            // Past node A's last lease, by the store's clock, which follows A's.
            a.Clock.Advance(TimeSpan.FromMinutes(2));
            var logB = new TimeoutLog();
            await using var b = await JobNode.StartAsync(store.Inner, worker: true, configure: c => c.AddTimeoutJobs(logB));
            await b.RunRecoveryAsync();
            await b.RunUntilAsync(() => b.Store.ClaimsAnsweredBy(b.Id) >= 3, "node B polled for jobs");

            var job = store.Inner.Job(id);
            job.State.Should().Be(JobState.Cancelled, "the cancel wins whichever way it raced the check");
            logB.Started.Should().Be(0, "the job never runs again");
            (JobState? From, JobTransitionReason Reason, string Node) expected = cancelAt switch
            {
                CancelAt.AfterTheRelease => (JobState.Enqueued, JobTransitionReason.Cancelled, "operator"),
                _ => (JobState.Processing, JobTransitionReason.Cancelled, a.Id),
            };
            var last = store.Inner.History(id)[^1];
            (last.From, last.Reason, last.Node).Should().Be(expected, "cancelled at the check, after its refused release, or by the cancel itself");
            a.Logged("JobReleaseRefused").Should().BeEmpty();
        }
        finally
        {
            hold.TrySetResult();
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-29")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-191")]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RequestLandingBetweenTheCheckAndTheRelease_HasTheRefusedReleaseCancelTheJob_AtAnyAttempt(int attempt)
    {
        var log = new TimeoutLog();
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(
            store, log, storeClock, b => b.AddObserver<RecordingObserver>(events), ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, maxAttempts: 3, attempt: attempt);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, attempt), "the handler started");
            store.HoldRelease = hold.Task;
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await Eventually.Async(() => store.HeldReleases == 1, "the check found no request and began to hand the job back");
            await store.Inner.CancelJobAsync(id, "operator", Ct);
            hold.SetResult();
            await stop.StoppedAsync();

            var job = store.Inner.Job(id);
            (job.State, job.Attempt, job.LeaseOwner).Should().Be(
                (JobState.Cancelled, attempt, (string?)null), "the store refused the release, so the node cancelled the job instead of leaving it to its lease");
            var cancelled = store.Inner.History(id)[^1];
            (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node).Should().Be(
                (JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, node.Id));
            store.Inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(AttemptDetachment.Abandoned);
            node.Logged("JobReleaseRefused").Should().BeEmpty();
            node.Logged("RequestedCancellationDone").Should().ContainSingle().Which.Message.Should().Contain("still running at shutdown");
            events.Of(id).Where(e => e.Event == "OnCancelled").Should().ContainSingle().Which.Job.Node.Should().Be(node.Id);
        }
        finally
        {
            hold.TrySetResult();
            log.ReleaseAll();
        }
    }
}
