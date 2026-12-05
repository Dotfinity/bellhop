using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Jobs.ContinuationTesting;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// IJobClient.ChainAsync on real nodes: the whole chain is stored in one step, its steps run one after another, a
/// dead-lettered step waits for a requeue, and a step whose key is held either refuses the chain or is continued.
/// </summary>
public sealed class ChainTests
{
    private const string _traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-121")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    public async Task Scn121_RequeuingADeadLetteredChainStep_RevivesTheChain_WithoutTheOperatorTouchingTheNextStep()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var steps = await client.Client.ChainAsync(
            [
                new ChainStep(new StepJob("import", FailTimes: 1), new EnqueueOptions { MaxAttempts = 1 }),
                new ChainStep(new StepJob("report"), InElsewhere),
            ],
            Ct);
        var (import, report) = (steps[0].JobId, steps[1].JobId);
        (store.Job(import).State, store.Job(report).State).Should().Be((JobState.Enqueued, JobState.Awaiting));

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => store.Job(import).State == JobState.DeadLettered, "import threw and was dead-lettered");
        store.Job(report).State.Should().Be(JobState.Awaiting, "a dead-lettered step leaves the rest of the chain awaiting");

        (await client.Client.RequeueAsync(import, Ct)).Should().BeTrue();
        await worker.RunUntilAsync(() => store.Job(import).State == JobState.Succeeded, "import was claimed again and succeeded");

        store.Job(report).State.Should().Be(JobState.Enqueued);
        var released = store.History(report)[^1];
        (released.From, released.To, released.Reason, released.Node)
            .Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentSucceeded, worker.Id));
        log.Of("import").Should().HaveCount(2);
    }

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-169")]
    public async Task Chain_StoresTheFirstStepEnqueued_AndEachLaterStepAnOnSuccessContinuationOfTheOneBefore_ThenRunsThemInOrder()
    {
        var log = new StepLog();
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log).AddObserver<RecordingObserver>(events));

        var steps = await client.Client.ChainAsync([new ChainStep(new StepJob("a")), new ChainStep(new StepJob("b")), new ChainStep(new StepJob("c"))], Ct);

        steps.Should().AllSatisfy(r => r.WasDuplicate.Should().BeFalse());
        var (a, b, c) = (store.Job(steps[0].JobId), store.Job(steps[1].JobId), store.Job(steps[2].JobId));
        (a.State, a.ParentId, a.ContinuationCondition).Should().Be((JobState.Enqueued, (JobId?)null, (ContinuationCondition?)null));
        (b.State, b.ParentId, b.ContinuationCondition).Should().Be((JobState.Awaiting, (JobId?)a.Id, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        (c.State, c.ParentId, c.ContinuationCondition).Should().Be((JobState.Awaiting, (JobId?)b.Id, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        events.All.Select(e => (e.Event, e.Job.JobId, e.Job.Node)).Should().Equal(
            [("OnEnqueued", a.Id, client.Id), ("OnEnqueued", b.Id, client.Id), ("OnEnqueued", c.Id, client.Id)], "each step created raises OnEnqueued once");
        var chained = client.Logged("ChainCreated").Should().ContainSingle().Which;
        (chained.EventId.Id, chained.Level, chained.Value("StepCount"), chained.Value("CreatedCount"), chained.Value("FirstJobId"))
            .Should().Be((2193, LogLevel.Debug, (object)3, (object)3, (object)a.Id));

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => store.Job(c.Id).State == JobState.Succeeded, "the chain ran");

        log.Runs.Select(r => r.Label).Should().Equal("a", "b", "c");
        log.Of("c").Single().ParentId.Should().Be(b.Id, "each later step's parent is the step before it");
    }

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-173")]
    public async Task CancellingAChainStep_CancelsEveryLaterStep()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var steps = await node.Client.ChainAsync([new ChainStep(new StepJob("a")), new ChainStep(new StepJob("b")), new ChainStep(new StepJob("c"))], Ct);

        (await node.Client.CancelAsync(steps[1].JobId, Ct)).Should().Be(JobState.Cancelled);

        steps.Select(r => store.Job(r.JobId).State).Should().Equal(JobState.Enqueued, JobState.Cancelled, JobState.Cancelled);
        store.History(steps[2].JobId)[^1].Reason.Should().Be(JobTransitionReason.ParentCancelled);
    }

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-16")]
    public async Task AChainCreatedByAHandler_HasTheRunningJobAsItsFirstStepsParent_AndCarriesItsTraceContext()
    {
        var log = new StepLog();
        var created = new CreatedLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var running = (await store.CreateJobAsync(
            new NewJob("ContinuingJob", JsonSerializer.Serialize(new ContinuingJob("r", ContinueHow.Chain)), "default", traceParent: _traceParent, traceState: "vendor=a"),
            "test",
            Ct)).JobId;
        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log, created));

        await worker.RunUntilAsync(
            () => created.Of("r").Count == 2 && store.Job(created.Of("r")[1]).State == JobState.Succeeded, "the handler's chain ran");

        var (first, second) = (store.Job(created.Of("r")[0]), store.Job(created.Of("r")[1]));
        (first.ParentId, first.ContinuationCondition).Should().Be(((JobId?)running, (ContinuationCondition?)null));
        (second.ParentId, second.ContinuationCondition).Should().Be(((JobId?)first.Id, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        new[] { first, second }.Should().AllSatisfy(j => (j.TraceParent, j.TraceState).Should().Be((_traceParent, "vendor=a")));
        log.Of("r-1").Single().ParentId.Should().Be(running);
    }

    [Fact]
    [Trait("Req", "REQ-176")]
    public async Task Chain_WithNoStepsOrANullStep_IsRefused_AndStoresNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));

        await FluentActions.Awaiting(() => node.Client.ChainAsync([], Ct)).Should().ThrowAsync<ArgumentException>().WithParameterName("steps");
        await FluentActions.Awaiting(() => node.Client.ChainAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>().WithParameterName("steps");
        await FluentActions.Awaiting(() => node.Client.ChainAsync([new ChainStep(new StepJob("a")), null!], Ct))
            .Should().ThrowAsync<ArgumentNullException>().WithParameterName("steps");
        await FluentActions.Awaiting(() => node.Client.ChainAsync([new ChainStep(new StepJob("a")), new ChainStep(new NotAJob())], Ct))
            .Should().ThrowAsync<InvalidOperationException>("the second step's type is not registered");
        FluentActions.Invoking(() => new ChainStep(null!)).Should().Throw<ArgumentNullException>().WithParameterName("job");

        store.JobCount().Should().Be(0, "a refused chain stores no step");
    }

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-169")]
    public async Task AChainStepWhoseKeyIsHeld_UnderError_FailsTheCall_StoresNoStep_AndRaisesNoEvent()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var holder = (await node.Client.EnqueueAsync(new StepJob("holder"), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;
        events.All.Clear();

        var chain = () => node.Client.ChainAsync(
            [
                new ChainStep(new StepJob("a")),
                new ChainStep(new StepJob("b"), new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = DuplicatePolicy.Error }),
                new ChainStep(new StepJob("c")),
            ],
            Ct);

        var refused = (await chain.Should().ThrowAsync<DuplicateJobException>()).Which;
        (refused.ExistingJobId, refused.UniqueKey).Should().Be((holder, "k"));
        store.JobCount().Should().Be(1, "no step was stored");
        events.All.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-176")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public async Task AChainStepWhoseKeyIsHeld_UnderIgnoreOrReplaceSchedule_ReturnsTheHolder_AndTheNextStepContinuesIt(DuplicatePolicy policy)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var holder = (await node.Client.EnqueueAsync(new StepJob("holder"), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;

        var steps = await node.Client.ChainAsync(
            [
                new ChainStep(new StepJob("a")),
                new ChainStep(new StepJob("b"), new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = policy }),
                new ChainStep(new StepJob("c")),
            ],
            Ct);

        steps.Select(r => r.WasDuplicate).Should().Equal(false, true, false);
        steps[1].JobId.Should().Be(holder);
        var c = store.Job(steps[2].JobId);
        (c.State, c.ParentId, c.ContinuationCondition).Should().Be((JobState.Awaiting, (JobId?)holder, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        store.JobCount().Should().Be(3);
        events.All.Where(e => e.Event == "OnEnqueued").Select(e => e.Job.JobId).Should().Equal(holder, steps[0].JobId, steps[2].JobId);
        node.Logged("ChainCreated").Single().Value("CreatedCount").Should().Be(2);
    }
}
