using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Jobs.ContinuationTesting;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// IJobClient.ContinueWithAsync on real nodes: a continuation waits for its parent's outcome, which enqueues or cancels
/// it; one added to a finished parent is resolved at once, and one added to a missing parent is refused.
/// </summary>
public sealed class ContinuationTests
{
    private const string _traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-108")]
    [Trait("Req", "REQ-172")]
    public async Task Scn108_AnOnFailureContinuation_IsEnqueued_WhenItsParentIsDeadLettered()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var p = (await client.Client.EnqueueAsync(new StepJob("p", FailTimes: 1), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
        var c = (await client.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnFailure, InElsewhere, Ct)).JobId;
        store.Job(c).State.Should().Be(JobState.Awaiting);

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => store.Job(p).State == JobState.DeadLettered, "p was claimed and dead-lettered");

        (store.Job(p).State, store.Job(c).State).Should().Be((JobState.DeadLettered, JobState.Enqueued));
        var released = store.History(c)[^1];
        (released.From, released.To, released.Reason, released.Node)
            .Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentDeadLettered, worker.Id));
    }

    [Fact]
    [Trait("Req", "SCN-109")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    public async Task Scn109_AnOnSuccessContinuation_IsNeverEnqueued_WhenItsParentIsDeadLettered()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var p = (await client.Client.EnqueueAsync(new StepJob("p", FailTimes: 1), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
        var c = (await client.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => store.Job(p).State == JobState.DeadLettered, "p was claimed and dead-lettered");
        await worker.RunPromotionAsync();
        await worker.RunRecoveryAsync();

        store.Job(c).State.Should().Be(JobState.Awaiting, "an OnSuccess continuation is released only by its parent's success");
        store.History(c).Should().ContainSingle().Which.To.Should().Be(JobState.Awaiting);
        log.Of("c").Should().BeEmpty("it never ran");
    }

    [Fact]
    [Trait("Req", "SCN-118")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-134")]
    public async Task Scn118_CancellingAScheduledParent_CancelsItsOnCompletionContinuation_WhichIsNeverEnqueued()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var p = (await node.Client.ScheduleAsync(new StepJob("p"), TimeSpan.FromDays(1), ct: Ct)).JobId;
        var c = (await node.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;
        store.Job(c).State.Should().Be(JobState.Awaiting);

        (await node.Client.CancelAsync(p, Ct)).Should().Be(JobState.Cancelled);

        (store.Job(p).State, store.Job(c).State).Should().Be((JobState.Cancelled, JobState.Cancelled));
        Shape(store.History(c)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created), (JobState.Awaiting, JobState.Cancelled, JobTransitionReason.ParentCancelled));
    }

    [Fact]
    [Trait("Req", "SCN-123")]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-145")]
    public async Task Scn123_AContinuationOfAParentRemovedByRetention_IsRefused_NamingTheParent_AndNothingIsStored()
    {
        var events = new EventLog();
        var clock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var j1 = await MemoryJobs.InStateAsync(store, JobState.Succeeded, by => clock.Now += by);
        clock.Now += TimeSpan.FromDays(8);
        var week = TimeSpan.FromDays(7);
        (await store.RemoveExpiredJobsAsync(week, week, week, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).Should().Equal(j1);
        var before = store.JobCount();

        var add = () => node.Client.ContinueWithAsync(j1, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct);

        var refused = (await add.Should().ThrowAsync<ParentJobNotFoundException>()).Which;
        refused.ParentId.Should().Be(j1);
        refused.Message.Should().Contain(j1.Value);
        store.JobCount().Should().Be(before, "nothing is stored");
        events.All.Should().BeEmpty("no job was created");
    }

    [Fact]
    [Trait("Req", "INV-138")]
    [Trait("Req", "TECH-19")]
    public async Task AParentNoStoredJobHas_IsAJobNotFound_WhoseJobIdIsTheParents_SoOneCatchTakesEveryMissingJob()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = new JobId("no-such-parent");

        var refused = (await FluentActions.Awaiting(() => node.Client.ContinueWithAsync(parent, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct))
            .Should().ThrowAsync<JobNotFoundException>()).Which;

        var parentNotFound = refused.Should().BeOfType<ParentJobNotFoundException>().Subject;
        (refused.JobId, parentNotFound.ParentId).Should().Be((parent, parent));
        refused.Message.Should().StartWith($"No continuation was added: the store has no job {parent} to continue.", "it keeps its own message");
        new ParentJobNotFoundException("by hand").JobId.Should().BeNull("an exception made without an id has none");
        FluentActions.Invoking(() => new ParentJobNotFoundException((JobId)null!)).Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-144")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueWith_ToAParentIdNoStoredJobHas_ThrowsParentJobNotFound_NamingTheId_AndStoresNothing(bool deleted)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = new JobId("no-such-job");
        if (deleted)
        {
            parent = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
            (await node.Client.DeleteAsync(parent, Ct)).Should().BeTrue();
        }

        var before = store.JobCount();

        foreach (var condition in new[] { ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion })
        {
            var add = () => node.Client.ContinueWithAsync(parent, new StepJob("c"), condition, ct: Ct);

            var refused = (await add.Should().ThrowAsync<ParentJobNotFoundException>()).Which;
            refused.Should().BeAssignableTo<InvalidOperationException>();
            (refused.ParentId, refused.Message.Contains(parent.Value, StringComparison.Ordinal)).Should().Be((parent, true));
        }

        store.JobCount().Should().Be(before);
    }

    [Theory]
    [Trait("Req", "REQ-170")]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task ContinueWith_WithAConditionNoSingleParentDecides_IsRefused_AndStoresNothing(int condition)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;

        var add = () => node.Client.ContinueWithAsync(parent, new StepJob("c"), (ContinuationCondition)condition, ct: Ct);

        (await add.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("condition");
        store.JobCount().Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-170")]
    public async Task ContinueWith_WithoutAParentIdOrAJob_IsRefused_AndStoresNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;

        await FluentActions.Awaiting(() => node.Client.ContinueWithAsync(null!, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct))
            .Should().ThrowAsync<ArgumentNullException>().WithParameterName("parentId");
        await FluentActions.Awaiting(() => node.Client.ContinueWithAsync<StepJob>(parent, null!, ContinuationCondition.OnSuccess, ct: Ct))
            .Should().ThrowAsync<ArgumentNullException>().WithParameterName("job");
        await FluentActions.Awaiting(() => node.Client.ContinueWithAsync(parent, new NotAJob(), ContinuationCondition.OnSuccess, ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>("the job type is not registered");

        store.JobCount().Should().Be(1);
    }

    [Theory]
    [Trait("Req", "REQ-150")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public async Task ContinueWith_WithAKeyAnActiveJobHolds_UnderIgnoreOrReplaceSchedule_ReturnsTheHolder_AndCreatesNothing(DuplicatePolicy policy)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var holder = (await node.Client.EnqueueAsync(new StepJob("h"), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;
        var parent = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;

        var result = await node.Client.ContinueWithAsync(
            parent, new StepJob("c"), ContinuationCondition.OnSuccess, new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = policy }, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        store.JobCount().Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-152")]
    public async Task ContinueWith_WithAKeyAnActiveJobHolds_UnderError_ThrowsDuplicateJob_AndCreatesNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
        var holder = (await node.Client.ContinueWithAsync(parent, new StepJob("h"), ContinuationCondition.OnFailure, new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;

        var add = () => node.Client.ContinueWithAsync(
            parent, new StepJob("c"), ContinuationCondition.OnSuccess, new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = DuplicatePolicy.Error }, Ct);

        (await add.Should().ThrowAsync<DuplicateJobException>()).Which.ExistingJobId.Should().Be(holder, "the awaiting continuation holds the key");
        store.JobCount().Should().Be(2);
    }

    [Theory]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-169")]
    [InlineData(JobState.Succeeded, ContinuationCondition.OnSuccess, JobState.Enqueued)]
    [InlineData(JobState.Succeeded, ContinuationCondition.OnFailure, JobState.Cancelled)]
    [InlineData(JobState.DeadLettered, ContinuationCondition.OnCompletion, JobState.Enqueued)]
    [InlineData(JobState.DeadLettered, ContinuationCondition.OnSuccess, JobState.Awaiting)]
    [InlineData(JobState.Cancelled, ContinuationCondition.OnSuccess, JobState.Cancelled)]
    public async Task ContinueWith_ToAFinishedParent_StoresTheContinuationResolved_AndLogsTheStateItWasStoredIn(
        JobState parentState, ContinuationCondition condition, JobState expected)
    {
        var clock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = await MemoryJobs.InStateAsync(store, parentState, by => clock.Now += by);

        var id = (await node.Client.ContinueWithAsync(parent, new StepJob("c"), condition, ct: Ct)).JobId;

        (store.Job(id).State, store.Job(id).ParentId).Should().Be((expected, (JobId?)parent));
        var added = node.Logged("ContinuationAdded").Should().ContainSingle().Which;
        (added.EventId.Id, added.Level).Should().Be((2192, LogLevel.Debug));
        (added.Value("JobId"), added.Value("ParentId"), added.Value("Condition"), added.Value("State"))
            .Should().Be((id, parent, condition, expected));
    }

    [Fact]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "REQ-171")]
    public async Task AReleasedContinuation_RunsWithItsParentAsItsJobContextsParentId_AndItsReleaseIsLogged()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var p = (await client.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
        var c = (await client.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        // The release is logged after p's success write commits, so c can run on another slot before it is.
        await worker.RunUntilAsync(
            () => store.Job(c).State == JobState.Succeeded && worker.Logged("ContinuationEnqueued").Count > 0, "the continuation ran and its release was logged");

        var context = log.Of("c").Should().ContainSingle().Subject;
        (context.JobId, context.ParentId).Should().Be((c, (JobId?)p));
        log.Runs.Select(r => r.Label).Should().Equal("p", "c");
        var released = worker.Logged("ContinuationEnqueued").Should().ContainSingle().Which;
        (released.EventId.Id, released.Level, released.Value("JobId"), released.Value("ParentId"))
            .Should().Be((2190, LogLevel.Debug, (object)c, (object)p));
    }

    [Fact]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    public async Task AnOnFailureContinuationOfAParentThatSucceeds_IsCancelledWithItsOwnContinuations_AndEachCancelIsLogged()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var p = (await client.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
        var c = (await client.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        var below = (await client.Client.ContinueWithAsync(c, new StepJob("below"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(new StepLog()));
        // The cancels are logged after the success write commits, so the store shows p succeeded before they are.
        await worker.RunUntilAsync(
            () => store.Job(p).State == JobState.Succeeded && worker.Logged("ContinuationCancelled").Count >= 2, "p succeeded and its cancels were logged");

        (store.History(c)[^1].Reason, store.History(below)[^1].Reason).Should().Be((JobTransitionReason.ConditionNotMet, JobTransitionReason.ParentCancelled));
        var cancels = worker.Logged("ContinuationCancelled");
        cancels.Select(e => e.Value("JobId")).Should().Equal(c, below);
        cancels.Should().AllSatisfy(e => (e.EventId.Id, e.Level).Should().Be((2191, LogLevel.Information)));
    }

    [Fact]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-171")]
    public async Task AContinuationAddedByAHandler_ContinuesTheJobItNames_AndCarriesTheRunningJobsTraceContext()
    {
        var log = new StepLog();
        var created = new CreatedLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log, created));
        var other = (await client.Client.EnqueueAsync(new StepJob("other"), InElsewhere, Ct)).JobId;
        var ofAnother = (await store.CreateJobAsync(
            Job(new ContinuingJob("r", ContinueHow.OfAnother, other.Value), _traceParent, "vendor=a"), "test", Ct)).JobId;
        var ofItself = (await store.CreateJobAsync(Job(new ContinuingJob("s", ContinueHow.OfItself), _traceParent, null), "test", Ct)).JobId;

        await using var runner = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log, created));
        await runner.RunUntilAsync(
            () => created.Of("r").Count == 1 && created.Of("s").Count == 1 && store.Job(created.Of("s")[0]).State == JobState.Succeeded,
            "both handlers added their continuations, and the one of the running job ran");

        var continuesAnother = store.Job(created.Of("r")[0]);
        (continuesAnother.ParentId, continuesAnother.State, continuesAnother.ContinuationCondition)
            .Should().Be(((JobId?)other, JobState.Awaiting, (ContinuationCondition?)ContinuationCondition.OnSuccess), "its parent is the job it continues, still enqueued");
        (continuesAnother.TraceParent, continuesAnother.TraceState).Should().Be((_traceParent, "vendor=a"), "it carries the running job's trace context");
        store.Job(ofAnother).State.Should().Be(JobState.Succeeded);
        var continuesItself = store.Job(created.Of("s")[0]);
        (continuesItself.ParentId, continuesItself.TraceParent).Should().Be(((JobId?)ofItself, _traceParent));
        log.Of("s-next").Should().ContainSingle().Which.ParentId.Should().Be(ofItself, "the running job's success released it");
    }

    [Theory]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-174")]
    [InlineData(2, JobState.Succeeded)]
    [InlineData(5, JobState.DeadLettered)]
    public async Task AParentThatRetries_LeavesItsContinuationsAwaitingThroughEveryRetry_AndItsOutcomeResolvesThem(int failTimes, JobState outcome)
    {
        var (store, storeClock) = Execution.RetryTesting.FollowingStore();
        var node = JobNode.Create(store, worker: true, configure: b => b.AddStepJobs(new StepLog()));
        storeClock.Source = node.Clock;
        await node.Host.StartAsync(Ct);
        await using var _ = node;
        var p = (await node.Client.EnqueueAsync(
            new StepJob("p", failTimes), new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)] }, Ct)).JobId;
        var children = new Dictionary<ContinuationCondition, JobId>();
        foreach (var condition in new[] { ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion })
        {
            children[condition] = (await node.Client.ContinueWithAsync(p, new StepJob($"c-{condition}"), condition, InElsewhere, Ct)).JobId;
        }

        var resolvedEarly = 0;
        await node.RunUntilAsync(
            () => store.Inner.Job(p).State == outcome,
            "the parent reached its outcome",
            TimeSpan.FromSeconds(20),
            meanwhile: () =>
            {
                // The continuations first: one resolved means its parent had reached its outcome.
                var awaiting = children.Values.All(id => store.Inner.Job(id).State == JobState.Awaiting);
                if (!awaiting && store.Inner.Job(p).State is not (JobState.Succeeded or JobState.DeadLettered))
                {
                    resolvedEarly++;
                }
            });

        resolvedEarly.Should().Be(0, "a failed attempt that will be retried resolves nothing");
        store.Inner.History(p).Count(t => t.To == JobState.Failed).Should().Be(2, "the parent retried twice");
        var states = children.ToDictionary(c => c.Key, c => store.Inner.Job(c.Value).State);
        states.Should().Equal(outcome == JobState.Succeeded
            ? new Dictionary<ContinuationCondition, JobState>
            {
                [ContinuationCondition.OnSuccess] = JobState.Enqueued,
                [ContinuationCondition.OnFailure] = JobState.Cancelled,
                [ContinuationCondition.OnCompletion] = JobState.Enqueued,
            }
            : new Dictionary<ContinuationCondition, JobState>
            {
                [ContinuationCondition.OnSuccess] = JobState.Awaiting,
                [ContinuationCondition.OnFailure] = JobState.Enqueued,
                [ContinuationCondition.OnCompletion] = JobState.Enqueued,
            });
    }

    [Fact]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-173")]
    public async Task AContinuationOfAParentThatStaysUnroutable_AwaitsHoweverFarTheClockMoves_AndAnOperatorCancelResolvesIt()
    {
        var (store, storeClock) = Execution.RetryTesting.FollowingStore();
        var node = JobNode.Create(store, worker: true, configure: b => b.AddStepJobs(new StepLog()));
        storeClock.Source = node.Clock;
        await node.Host.StartAsync(Ct);
        await using var _ = node;
        var orphan = ((InMemoryJobStore)store.Inner).InsertForTest(new NewJob("Orphan", "{}", "default"), JobState.Unroutable);
        var cancelledDirectly = (await node.Client.ContinueWithAsync(orphan, new StepJob("c1"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;
        var cancelledWithIt = (await node.Client.ContinueWithAsync(orphan, new StepJob("c2"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        for (var day = 0; day < 30; day++)
        {
            node.Clock.Advance(TimeSpan.FromDays(1));
            await node.RunHeartbeatsAsync();
        }

        store.Inner.Job(orphan).State.Should().Be(JobState.Unroutable, "no node can run it");
        (store.Inner.Job(cancelledDirectly).State, store.Inner.Job(cancelledWithIt).State).Should().Be((JobState.Awaiting, JobState.Awaiting));

        (await node.Client.CancelAsync(cancelledDirectly, Ct)).Should().Be(JobState.Cancelled);
        (await node.Client.CancelAsync(orphan, Ct)).Should().Be(JobState.Cancelled);

        store.Inner.History(cancelledDirectly)[^1].Reason.Should().Be(JobTransitionReason.Cancelled);
        (store.Inner.Job(cancelledWithIt).State, store.Inner.History(cancelledWithIt)[^1].Reason)
            .Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled));
    }

    [Fact]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "REQ-134")]
    public async Task AContinuationOfAParentThatStaysFailed_WithNoWorkerRunning_AwaitsHoweverFarTheClockMoves_AndAnOperatorCancelResolvesIt()
    {
        var clock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var parent = store.InsertForTest(new NewJob("StepJob", "{\"Label\":\"p\"}", "default"), JobState.Failed, retryAt: JobNode.Start.AddMinutes(1), attempt: 1);
        var c = (await node.Client.ContinueWithAsync(parent, new StepJob("c"), ContinuationCondition.OnFailure, ct: Ct)).JobId;

        clock.Now += TimeSpan.FromDays(365);
        node.Clock.Advance(TimeSpan.FromDays(365));

        (store.Job(parent).State, store.Job(c).State).Should().Be((JobState.Failed, JobState.Awaiting), "no node with a worker promotes the retry");

        (await node.Client.CancelAsync(c, Ct)).Should().Be(JobState.Cancelled);
        store.History(c)[^1].Reason.Should().Be(JobTransitionReason.Cancelled);
        store.Job(parent).State.Should().Be(JobState.Failed, "cancelling a continuation leaves its parent as it is");
    }

    private static NewJob Job(ContinuingJob job, string traceParent, string? traceState) =>
        new("ContinuingJob", JsonSerializer.Serialize(job), "default", traceParent: traceParent, traceState: traceState);

    private static (JobState? From, JobState To, JobTransitionReason Reason)[] Shape(IReadOnlyList<JobTransition> history) =>
        [.. history.Select(t => (t.From, t.To, t.Reason))];
}
