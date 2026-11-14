using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// <see cref="IJobClient.CancelAsync"/>: a job that is not processing is cancelled before the call returns, a processing
/// one has its request recorded and its handler's token signalled on the node running it, and a finished or unknown job
/// is left as it is. Hosts over the in-memory store, with fake clocks.
/// </summary>
public sealed class CancelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> NotProcessing => new(JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Failed, JobState.Unroutable);

    [Theory]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(NotProcessing))]
    public async Task CancelAsync_OfAJobThatIsNotProcessing_CancelsItBeforeReturning_AndRaisesOnCancelledOnceAfterTheWrite(JobState state)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddObserver<FailureObserver>(events));
        var id = Insert(store, state);
        var attempt = store.Job(id).Attempt;

        var result = await node.Client.CancelAsync(id, Ct);

        result.Should().Be(JobState.Cancelled);
        store.Job(id).State.Should().Be(JobState.Cancelled, "the job is cancelled by the time the call returns");
        var cancelled = store.History(id)[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node).Should().Be((state, JobState.Cancelled, JobTransitionReason.Cancelled, node.Id));
        var heard = events.Of(id).Should().ContainSingle("OnCancelled is raised once, before the call returns").Subject;
        (heard.Event, heard.Job.Node, heard.Job.Attempt, heard.Job.Queue, heard.Job.Exception).Should().Be(
            ("OnCancelled", node.Id, attempt, "default", (Exception?)null));
        events.States[$"OnCancelled {id} {attempt}"].Should().Be((JobState.Cancelled, attempt), "the event comes after the write committed");
        var logged = node.Logged("JobCancelled").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("JobId"), logged.Value("FromState"), logged.Value("Node"))
            .Should().Be((2075, LogLevel.Information, (object?)id, (object?)state, (object?)node.Id));
    }

    [Theory]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-169")]
    [MemberData(nameof(NotProcessing))]
    public async Task CancelAsync_Repeated_ReportsTheJobCancelled_AndRaisesNoSecondEvent(JobState state)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddObserver<FailureObserver>(events));
        var id = Insert(store, state);
        await node.Client.CancelAsync(id, Ct);
        var transitions = store.History(id).Count;

        var again = await node.Client.CancelAsync(id, Ct);

        again.Should().Be(JobState.Cancelled, "a cancel whose answer was lost can be repeated safely");
        store.History(id).Should().HaveCount(transitions);
        events.Of(id).Should().ContainSingle();
        node.Logged("JobCancelled").Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-19")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    public async Task CancelAsync_OfAFinishedJob_ReportsItsState_AndChangesNothing(JobState state)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddObserver<FailureObserver>(events));
        var id = store.InsertForTest(Plain(), state, attempt: 1);
        var before = store.Job(id);

        var result = await node.Client.CancelAsync(id, Ct);

        result.Should().Be(state);
        store.Job(id).Should().BeEquivalentTo(before);
        store.History(id).Should().BeEmpty();
        events.All.Should().BeEmpty();
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2075 || e.EventId.Id == 2076 || e.EventId.Id == 2003);
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-19")]
    public async Task CancelAsync_ForAnIdNoJobHas_ReturnsNull_AndThrowsNothing()
    {
        var events = new EventLog();
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new ManualClock(JobNode.Start)), configure: b => b.AddObserver<FailureObserver>(events));

        (await node.Client.CancelAsync(new JobId("no-such-job"), Ct)).Should().BeNull();

        events.All.Should().BeEmpty();
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2075 || e.EventId.Id == 2003);
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task CancelAsync_StoreFailure_IsLoggedWithTheJobId_AndThrown()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { CancelFailure = failure };
        await using var node = await JobNode.StartAsync(store);

        (await FluentActions.Awaiting(() => node.Client.CancelAsync(new JobId("job-7"), Ct)).Should().ThrowAsync<IOException>())
            .Which.Should().BeSameAs(failure);

        var entry = node.Logged("JobCancelFailed").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level, entry.Value("JobId"), entry.Exception).Should().Be((2003, LogLevel.Error, (object?)new JobId("job-7"), (Exception?)failure));
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task CancelAsync_RejectsANullId_HonoursCancellation_AndNeedsARunningNode()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = store.InsertForTest(Plain(), JobState.Enqueued);
        await using var stopped = JobNode.Create(store);
        await using var node = await JobNode.StartAsync(store);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => node.Client.CancelAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => node.Client.CancelAsync(id, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => stopped.Client.CancelAsync(id, Ct)).Should().ThrowAsync<InvalidOperationException>();

        store.Job(id).State.Should().Be(JobState.Enqueued);
        node.Logged("JobCancelFailed").Should().BeEmpty("the caller's own cancellation is not the store's failure");
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "TECH-19")]
    public async Task CancelAsync_FromAClientNode_ForAJobRunningOnAWorker_RecordsTheRequest_AndTheWorkerSignalsItsHandlerWithinPollInterval()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var worker = ShutdownTesting.CreateWorker(store, log, storeClock);
        await using var client = await JobNode.StartAsync(store.Inner, clock: JobNode.Start);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await worker.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the worker started the handler");

            var result = await client.Client.CancelAsync(id, Ct);

            result.Should().Be(JobState.Processing, "the handler's outcome decides the rest");
            var job = store.Inner.Job(id);
            (job.State, job.CancellationRequested, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, true, worker.Id, 1));
            var requested = client.Logged("JobCancellationRequested").Should().ContainSingle().Subject;
            (requested.EventId.Id, requested.Level, requested.Value("JobId"), requested.Value("LeaseOwner"))
                .Should().Be((2076, LogLevel.Information, (object?)id, (object?)worker.Id));
            log.Run(1).Token.IsCancellationRequested.Should().BeFalse("the worker has not read the request yet");

            worker.Clock.Advance(worker.PollInterval);
            await Eventually.Async(() => log.Run(1).Token.IsCancellationRequested, "the worker signalled the handler's token");

            var signalled = worker.Logged("JobCancellationSignalled").Should().ContainSingle().Subject;
            (signalled.EventId.Id, signalled.Level, signalled.Value("JobId"), signalled.Value("Node"))
                .Should().Be((2077, LogLevel.Information, (object?)id, (object?)worker.Id));
            store.Inner.Job(id).State.Should().Be(JobState.Processing, "a handler that ignores its token keeps the job processing");
            client.Logged("JobCancelled").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    public async Task CancelAsync_Repeated_ForAProcessingJobWithARequest_ChangesNothing_AndIsSignalledOnce()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var worker = ShutdownTesting.CreateWorker(store, log, storeClock);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await worker.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the worker started the handler");
            await worker.Client.CancelAsync(id, Ct);
            await worker.RunUntilAsync(() => log.Run(1).Token.IsCancellationRequested, "the worker signalled the handler's token");
            var before = store.Inner.Job(id);
            var transitions = store.Inner.History(id).Count;

            var again = await worker.Client.CancelAsync(id, Ct);
            for (var i = 0; i < 3; i++)
            {
                worker.Clock.Advance(worker.PollInterval);
                await TimeoutTesting.SettleAsync();
            }

            again.Should().Be(JobState.Processing);
            store.Inner.Job(id).Should().BeEquivalentTo(before);
            store.Inner.History(id).Should().HaveCount(transitions);
            worker.Logged("JobCancellationRequested").Should().ContainSingle("only the call that recorded the request logs it");
            worker.Logged("JobCancellationSignalled").Should().ContainSingle("a run's token is signalled once");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    public async Task Worker_ReadsTheRequestsOnlyWhileItRunsAJobItHasNotSignalled()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var worker = ShutdownTesting.CreateWorker(store, log, storeClock);
        await worker.Host.StartAsync(Ct);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                worker.Clock.Advance(worker.PollInterval);
                await TimeoutTesting.SettleAsync();
            }

            store.CancellationReads.Should().Be(0, "an idle worker costs the store nothing more");

            var id = (await worker.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.IgnoresToken), new EnqueueOptions { Timeout = ShutdownTesting.NoTimeout }, Ct)).JobId;
            await worker.RunUntilAsync(() => log.HasStarted(1), "the worker started the handler");
            await worker.RunUntilAsync(() => store.CancellationReads > 0, "the worker read the requests while it ran the job");
            await worker.Client.CancelAsync(id, Ct);
            await worker.RunUntilAsync(() => log.Run(1).Token.IsCancellationRequested, "the worker signalled the handler's token");
            var reads = store.CancellationReads;

            for (var i = 0; i < 5; i++)
            {
                worker.Clock.Advance(worker.PollInterval);
                await TimeoutTesting.SettleAsync();
            }

            store.CancellationReads.Should().Be(reads, "every run the worker holds is already signalled");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "NFR-51")]
    public async Task RequestsThatCannotBeRead_AreWarnedAboutOnce_ThenAtDebug_AndTheRecoveryIsLogged_ThenTheHandlerIsSignalled()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var worker = ShutdownTesting.CreateWorker(store, log, storeClock);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await worker.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the worker started the handler");
            await worker.Client.CancelAsync(id, Ct);
            var failure = new IOException("the store is down");
            store.CancellationReadFailure = failure;

            await worker.RunUntilAsync(() => store.CancellationReads >= 3, "the worker tried three times");

            log.Run(1).Token.IsCancellationRequested.Should().BeFalse("the request was never read");
            var failed = worker.Logged("CancellationCheckFailed").Should().ContainSingle().Subject;
            (failed.EventId.Id, failed.Level, failed.Exception).Should().Be((2085, LogLevel.Warning, (Exception?)failure));
            worker.Logged("CancellationCheckStillFailing").Should().NotBeEmpty().And.AllSatisfy(e => (e.EventId.Id, e.Level).Should().Be((2086, LogLevel.Debug)));

            store.CancellationReadFailure = null;
            await worker.RunUntilAsync(() => log.Run(1).Token.IsCancellationRequested, "the worker signalled the handler's token");

            var recovered = worker.Logged("CancellationCheckRecovered").Should().ContainSingle().Subject;
            (recovered.EventId.Id, recovered.Level).Should().Be((2087, LogLevel.Information));
            store.Inner.Job(id).State.Should().Be(JobState.Processing);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "SCN-107")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-122")]
    public async Task ScheduledJobCancelledBeforeItsTime_IsNeverPromotedOrRun_WhenItsScheduledAtPasses()
    {
        var log = new TimeoutLog();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddTimeoutJobs(log));
        var id = (await node.Client.ScheduleAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), TimeSpan.FromDays(1), ct: Ct)).JobId;

        (await node.Client.CancelAsync(id, Ct)).Should().Be(JobState.Cancelled);
        storeClock.Now = JobNode.Start.AddDays(1).AddSeconds(1);
        await node.RunPromotionAsync();
        await node.RunPromotionAsync();

        log.Started.Should().Be(0, "the job never runs");
        store.Job(id).State.Should().Be(JobState.Cancelled);
        store.History(id).Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Scheduled, JobTransitionReason.Created),
            (JobState.Scheduled, JobState.Cancelled, JobTransitionReason.Cancelled));
    }

    private static JobId Insert(InMemoryJobStore store, JobState state) => state switch
    {
        JobState.Scheduled => store.InsertForTest(Plain(), state, scheduledAt: JobNode.Start.AddDays(1)),
        JobState.Failed => store.InsertForTest(Plain(), state, retryAt: JobNode.Start.AddMinutes(1), attempt: 1),
        _ => store.InsertForTest(Plain(), state),
    };

    private static NewJob Plain() => new("PlainJob", "{}", "default");
}
