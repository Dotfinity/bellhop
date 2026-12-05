using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static Bellhop.Tests.Jobs.ContinuationTesting;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// IJobClient.CreateBatchAsync and GetBatchAsync on real nodes: a batch is stored whole or not at all, its members run
/// with its id in their context, and its outcome releases each batch continuation once, also when a completed batch is
/// upgraded after a requeue.
/// </summary>
public sealed class BatchTests
{
    private const string _traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-114")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    public async Task Scn114_ABatchWhoseMembersAllSucceed_IsSucceeded_AndItsOnBatchSucceededContinuationIsEnqueuedExactlyOnce()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var batch = await client.Client.CreateBatchAsync(
            "scn-114",
            [new BatchJob(new StepJob("j1")), new BatchJob(new StepJob("j2"))],
            [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded, InElsewhere)],
            Ct);
        var (j1, j2, c) = (batch.Jobs[0].JobId, batch.Jobs[1].JobId, batch.Continuations[0].JobId);
        (await client.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Open);
        (store.Job(j1).State, store.Job(j2).State, store.Job(c).State).Should().Be((JobState.Enqueued, JobState.Enqueued, JobState.Awaiting));

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => worker.Logged("BatchContinuationEnqueued").Count == 1, "j1 and j2 succeeded and c was released");

        var b = await client.Client.GetBatchAsync(batch.BatchId, Ct);
        (b!.State, b.Name, b.MemberCount).Should().Be((BatchState.Succeeded, "scn-114", 2));
        foreach (var member in new[] { j1, j2 })
        {
            store.History(member).Select(t => t.Reason).Should().Equal(JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
        }

        store.Job(c).State.Should().Be(JobState.Enqueued);
        Shape(store.History(c)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created, client.Id),
            (JobState.Awaiting, JobState.Enqueued, JobTransitionReason.BatchSucceeded, worker.Id));
        log.Of("c").Should().BeEmpty("its queue is not drained, so it stays enqueued");

        var created = client.Logged("BatchCreated").Should().ContainSingle().Which;
        (created.EventId.Id, created.Level, created.Value("BatchId"), created.Value("BatchName"), created.Value("CreatedCount"),
                created.Value("MemberCount"), created.Value("ContinuationCount"), created.Value("State"))
            .Should().Be((2230, LogLevel.Debug, batch.BatchId, "scn-114", 2, 2, 1, BatchState.Open));
        var moved = worker.Logged("BatchStateChanged").Should().ContainSingle().Which;
        (moved.EventId.Id, moved.Level, moved.Value("BatchId"), moved.Value("BatchName"), moved.Value("State"))
            .Should().Be((2231, LogLevel.Information, batch.BatchId, "scn-114", BatchState.Succeeded));
        var released = worker.Logged("BatchContinuationEnqueued").Single();
        (released.EventId.Id, released.Level, released.Value("JobId"), released.Value("JobName"), released.Value("BatchId"))
            .Should().Be((2232, LogLevel.Debug, c, "StepJob", batch.BatchId));
        worker.Logged("ContinuationEnqueued").Should().BeEmpty("a batch continuation is logged as one");
    }

    [Fact]
    [Trait("Req", "SCN-119")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    public async Task Scn119_ACompletedBatch_IsUpgradedToSucceeded_OnceItsDeadLetteredMemberIsRequeuedAndSucceeds_AndItsContinuationIsEnqueuedOnce()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var once = new EnqueueOptions { MaxAttempts = 1 };
        var batch = await client.Client.CreateBatchAsync(
            "scn-119",
            [new BatchJob(new StepJob("j1"), once), new BatchJob(new StepJob("j2", FailTimes: 1), once)],
            [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded, InElsewhere)],
            Ct);
        var (j2, c) = (batch.Jobs[1].JobId, batch.Continuations[0].JobId);

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => worker.Logged("BatchStateChanged").Count == 1, "j1 succeeded, j2 was dead-lettered and the batch completed");

        (await client.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Completed);
        store.Job(j2).State.Should().Be(JobState.DeadLettered);
        store.Job(c).State.Should().Be(JobState.Awaiting, "a completed batch can still succeed");

        (await client.Client.RequeueAsync(j2, Ct)).Should().BeTrue();
        await worker.RunUntilAsync(() => worker.Logged("BatchContinuationEnqueued").Count == 1, "j2 ran again, succeeded, and the batch was upgraded");

        (await client.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Succeeded);
        worker.Logged("BatchStateChanged").Select(e => e.Value("State")).Should().Equal(BatchState.Completed, BatchState.Succeeded);
        log.Of("j2").Should().HaveCount(2);
        Shape(store.History(c)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created, client.Id),
            (JobState.Awaiting, JobState.Enqueued, JobTransitionReason.BatchSucceeded, worker.Id));
    }

    [Fact]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "REQ-177")]
    public async Task JobContext_GivesAMemberAndABatchContinuationTheirBatchsId_AndAnyOtherJobNone()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log));
        var batch = await client.Client.CreateBatchAsync(
            "context", [new BatchJob(new StepJob("m"))], [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchCompleted)], Ct);
        await client.Client.EnqueueAsync(new StepJob("plain"), ct: Ct);

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log));
        await worker.RunUntilAsync(() => log.Of("c").Count == 1 && log.Of("plain").Count == 1, "the member, the continuation and the plain job ran");

        var (member, continuation) = (log.Of("m").Single(), log.Of("c").Single());
        (member.BatchId, member.JobId).Should().Be((batch.BatchId, batch.Jobs[0].JobId));
        (continuation.BatchId, continuation.ParentId).Should().Be((batch.BatchId, (JobId?)null), "a batch continuation continues its batch, not a job");
        log.Of("plain").Single().BatchId.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-16")]
    public async Task ABatchCreatedByAHandler_HasTheRunningJobAsEachMembersParent_NoParentForItsContinuations_AndCarriesItsTraceContext()
    {
        var log = new StepLog();
        var created = new CreatedLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var running = (await store.CreateJobAsync(
            new NewJob(nameof(BatchingJob), JsonSerializer.Serialize(new BatchingJob("r")), "default", traceParent: _traceParent, traceState: "vendor=a"),
            "test",
            Ct)).JobId;
        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddStepJobs(log, created).AddJob<BatchingJob, BatchingJobHandler>());

        await worker.RunUntilAsync(() => log.Of("r-1").Count == 1 && log.Of("r-2").Count == 1, "the handler's batch ran");

        var ids = created.Of("r");
        var (first, second, continuation) = (store.Job(ids[0]), store.Job(ids[1]), store.Job(ids[2]));
        new[] { first, second }.Should().AllSatisfy(m => (m.ParentId, m.BatchId).Should().Be(((JobId?)running, continuation.BatchId)));
        (continuation.ParentId, continuation.ContinuationCondition).Should().Be(((JobId?)null, (ContinuationCondition?)ContinuationCondition.OnBatchCompleted));
        new[] { first, second, continuation }.Should().AllSatisfy(j => (j.TraceParent, j.TraceState).Should().Be((_traceParent, "vendor=a")));
        log.Of("r-1").Single().ParentId.Should().Be(running);
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-19")]
    public async Task CreateBatch_WithArgumentsThatBreakTheContract_IsRefused_StoresNothing_AndRaisesNoEvent()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        IReadOnlyList<BatchJob> jobs = [new BatchJob(new StepJob("a"))];
        Task<BatchResult> Create(string name, IReadOnlyList<BatchJob> members, IReadOnlyList<BatchContinuation>? continuations = null) =>
            node.Client.CreateBatchAsync(name, members, continuations, Ct);

        await FluentActions.Awaiting(() => Create(null!, jobs)).Should().ThrowAsync<ArgumentNullException>().WithParameterName("name");
        foreach (var name in new[] { "", " ", " lead", "trail ", "a\u0001b", new string('n', BatchInfo.MaxNameLength + 1) })
        {
            (await FluentActions.Awaiting(() => Create(name, jobs)).Should().ThrowAsync<ArgumentException>($"the name \"{name}\" is not valid"))
                .Which.Should().BeOfType<ArgumentException>().Which.ParamName.Should().Be("name");
        }

        await FluentActions.Awaiting(() => Create("b", null!)).Should().ThrowAsync<ArgumentNullException>().WithParameterName("jobs");
        (await FluentActions.Awaiting(() => Create("b", [])).Should().ThrowAsync<ArgumentException>()).Which.Should().BeOfType<ArgumentException>()
            .Which.ParamName.Should().Be("jobs");
        await FluentActions.Awaiting(() => Create("b", [jobs[0], null!])).Should().ThrowAsync<ArgumentNullException>().WithParameterName("jobs");
        await FluentActions.Awaiting(() => Create("b", jobs, [null!])).Should().ThrowAsync<ArgumentNullException>().WithParameterName("continuations");
        foreach (var condition in new[] { ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion, (ContinuationCondition)99 })
        {
            await FluentActions.Awaiting(() => Create("b", jobs, [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded), new BatchContinuation(new StepJob("c"), condition)]))
                .Should().ThrowAsync<ArgumentOutOfRangeException>($"{condition} is not a batch condition").WithParameterName("continuations");
        }

        await FluentActions.Awaiting(() => Create("b", [jobs[0], new BatchJob(new NotAJob())]))
            .Should().ThrowAsync<InvalidOperationException>("the second job's type is not registered");
        await FluentActions.Awaiting(() => Create("b", jobs, [new BatchContinuation(new NotAJob(), ContinuationCondition.OnBatchSucceeded)]))
            .Should().ThrowAsync<InvalidOperationException>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => node.Client.CreateBatchAsync("b", jobs, ct: cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        FluentActions.Invoking(() => new BatchJob(null!)).Should().Throw<ArgumentNullException>().WithParameterName("job");
        FluentActions.Invoking(() => new BatchContinuation(null!, ContinuationCondition.OnBatchSucceeded)).Should().Throw<ArgumentNullException>().WithParameterName("job");

        store.JobCount().Should().Be(0, "a refused batch stores no job");
        events.All.Should().BeEmpty();
        node.Logged("BatchCreated").Should().BeEmpty();

        var longest = await Create(new string('n', BatchInfo.MaxNameLength), jobs);
        (await node.Client.GetBatchAsync(longest.BatchId, Ct))!.Name.Should().HaveLength(BatchInfo.MaxNameLength);
    }

    [Theory]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-148")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchWithOneJobLargerThanPayloadHardLimit_FailsTheCall_AndStoresNoneOfIt(bool continuation)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var tooLarge = new BlobJob(new string('x', (int)new BellhopOptions().PayloadHardLimit));
        BatchJob[] members = continuation
            ? [new BatchJob(new StepJob("a")), new BatchJob(new StepJob("b"))]
            : [new BatchJob(new StepJob("a")), new BatchJob(tooLarge), new BatchJob(new StepJob("b"))];
        BatchContinuation[] continuations = continuation
            ? [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded), new BatchContinuation(tooLarge, ContinuationCondition.OnBatchCompleted)]
            : [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded)];

        await FluentActions.Awaiting(() => node.Client.CreateBatchAsync("too-large", members, continuations, Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>();

        store.JobCount().Should().Be(0, "neither the batch nor any member is stored");
        events.All.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-177")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchJobWhoseKeyIsHeld_UnderError_FailsTheCall_StoresNothingOfTheBatch_AndRaisesNoEvent(bool continuation)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var holder = (await node.Client.EnqueueAsync(new StepJob("holder"), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;
        events.All.Clear();
        var error = new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = DuplicatePolicy.Error };
        BatchJob[] members = continuation
            ? [new BatchJob(new StepJob("a")), new BatchJob(new StepJob("b"))]
            : [new BatchJob(new StepJob("a")), new BatchJob(new StepJob("b"), error), new BatchJob(new StepJob("c"))];
        BatchContinuation[] continuations = continuation
            ? [new BatchContinuation(new StepJob("d"), ContinuationCondition.OnBatchSucceeded), new BatchContinuation(new StepJob("e"), ContinuationCondition.OnBatchCompleted, error)]
            : [new BatchContinuation(new StepJob("d"), ContinuationCondition.OnBatchSucceeded)];

        var create = () => node.Client.CreateBatchAsync("duplicate", members, continuations, Ct);

        var refused = (await create.Should().ThrowAsync<DuplicateJobException>()).Which;
        (refused.ExistingJobId, refused.UniqueKey).Should().Be((holder, "k"));
        store.JobCount().Should().Be(1, "nothing of the batch was stored");
        events.All.Should().BeEmpty();
        node.Logged("BatchCreated").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-177")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public async Task ABatchJobWhoseKeyIsHeld_UnderIgnoreOrReplaceSchedule_ReturnsTheHolderAsADuplicate_AndTheBatchCountsOnlyTheMembersItCreated(
        DuplicatePolicy policy)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var holder = (await node.Client.EnqueueAsync(new StepJob("holder"), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;
        events.All.Clear();

        var batch = await node.Client.CreateBatchAsync(
            "ignored",
            [new BatchJob(new StepJob("a")), new BatchJob(new StepJob("b"), new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = policy })],
            [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded)],
            Ct);

        batch.Jobs.Select(r => r.WasDuplicate).Should().Equal(false, true);
        batch.Jobs[1].JobId.Should().Be(holder);
        batch.Continuations.Should().ContainSingle().Which.WasDuplicate.Should().BeFalse();
        (await node.Client.GetBatchAsync(batch.BatchId, Ct))!.MemberCount.Should().Be(1);
        store.Job(holder).BatchId.Should().BeNull("the holder does not join the batch");
        events.All.Where(e => e.Event == "OnEnqueued").Select(e => e.Job.JobId).Should().Equal(batch.Jobs[0].JobId, batch.Continuations[0].JobId);
        var created = node.Logged("BatchCreated").Single();
        (created.Value("CreatedCount"), created.Value("MemberCount")).Should().Be((1, 2));
    }

    [Theory]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-20")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchJobWithATransaction_IsRejected_EvenOnAStoreThatHasTheCapability_AndNothingIsStored(bool continuation)
    {
        using var transaction = new ForeignTransaction();
        var inTransaction = new EnqueueOptions { Transaction = transaction };
        var memory = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var store = new ObservedStore(memory) { Capabilities = StoreCapabilities.TransactionalEnqueue, CreatesInTransactionThroughInner = true };
        await using var node = await JobNode.StartAsync(store);

        var create = () => node.Client.CreateBatchAsync(
            "in-transaction",
            [new BatchJob(new PlainJob("a", 1)), new BatchJob(new PlainJob("b", 2), continuation ? null : inTransaction)],
            [new BatchContinuation(new PlainJob("c", 3), ContinuationCondition.OnBatchSucceeded, continuation ? inTransaction : null)],
            Ct);

        await create.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("A batch cannot be created inside the application's database transaction*nothing was stored*");
        memory.JobCount().Should().Be(0);
        store.TransactionalCreates.Should().BeEmpty();
        node.Logged("JobCreationFailed").Should().BeEmpty("the caller's mistake is thrown, not logged as a failure");
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "INV-132")]
    public async Task UnderInlineExecution_ABatchRunsItsMembers_ThenTheContinuationTheLastOneReleases_BeforeTheCallReturns()
    {
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log).EnableInlineExecution());

        var batch = await node.Client.CreateBatchAsync(
            "inline",
            [new BatchJob(new StepJob("m1")), new BatchJob(new StepJob("m2"))],
            [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded)],
            Ct);

        log.Runs.Select(run => run.Label).Should().Equal("m1", "m2", "c");
        store.Job(batch.Continuations[0].JobId).State.Should().Be(JobState.Succeeded);
        (await node.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Succeeded);
    }

    public static TheoryData<string> BrokenAnswers => new(
        "no answer", "no batch id", "a member missing", "a continuation missing", "a null creation", "the wrong state",
        "a member stored awaiting", "a continuation stored enqueued", "a refusal with a batch id", "a duplicate of a job without a key");

    [Theory]
    [Trait("Req", "REQ-177")]
    [MemberData(nameof(BrokenAnswers))]
    public async Task AStoreThatAnswersABatchAgainstTheContract_FailsTheCall_NamingTheStore_AndRaisesNoEvent(string broken)
    {
        var events = new EventLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        store.ChangeBatchCreation = c => broken switch
        {
            "no answer" => null!,
            "no batch id" => new BatchCreation(null, null, c.Members, c.Continuations),
            "a member missing" => new BatchCreation(c.BatchId, c.State, [c.Members[0]], c.Continuations),
            "a continuation missing" => new BatchCreation(c.BatchId, c.State, c.Members, []),
            "a null creation" => new BatchCreation(c.BatchId, c.State, [c.Members[0], null!], c.Continuations),
            "the wrong state" => new BatchCreation(c.BatchId, BatchState.Succeeded, c.Members, c.Continuations),
            "a member stored awaiting" => new BatchCreation(
                c.BatchId, c.State, [new JobCreation(c.Members[0].JobId, JobCreationOutcome.Created, JobState.Awaiting), c.Members[1]], c.Continuations),
            "a continuation stored enqueued" => new BatchCreation(
                c.BatchId, c.State, c.Members, [new JobCreation(c.Continuations[0].JobId, JobCreationOutcome.Created, JobState.Enqueued)]),
            "a refusal with a batch id" => new BatchCreation(
                c.BatchId, c.State, [c.Members[0], new JobCreation(new JobId("holder"), JobCreationOutcome.Duplicate)], c.Continuations),
            _ => new BatchCreation(c.BatchId, c.State, [new JobCreation(new JobId("holder"), JobCreationOutcome.Duplicate), c.Members[1]], c.Continuations),
        };
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));

        var create = () => node.Client.CreateBatchAsync(
            "broken",
            [new BatchJob(new StepJob("a")), new BatchJob(new StepJob("b"), new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = DuplicatePolicy.Error })],
            [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchSucceeded)],
            Ct);

        (await create.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(typeof(ObservedStore).FullName!);
        events.All.Should().BeEmpty("no event names a job the store's answer does not vouch for");
        node.Logged("BatchCreated").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-19")]
    public async Task GetBatch_ReadsTheBatchAsItIsNow_NullForAnUnknownId_AndAReadFailureIsLoggedWithTheIdAndThrown()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()));
        var batch = await node.Client.CreateBatchAsync("read", [new BatchJob(new StepJob("a")), new BatchJob(new StepJob("b"))], ct: Ct);

        var read = await node.Client.GetBatchAsync(batch.BatchId, Ct);

        (read!.Id, read.Name, read.State, read.MemberCount, read.CreatedAt).Should().Be((batch.BatchId, "read", BatchState.Open, 2, JobNode.Start));
        (await node.Client.GetBatchAsync("no-such-batch", Ct)).Should().BeNull();
        await FluentActions.Awaiting(() => node.Client.GetBatchAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>().WithParameterName("batchId");

        var failure = new IOException("connection reset");
        store.BatchReadFailure = failure;
        (await FluentActions.Awaiting(() => node.Client.GetBatchAsync("batch-7", Ct)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        var entry = node.Logged("BatchReadFailed").Should().ContainSingle().Which;
        (entry.EventId.Id, entry.Level, entry.Value("BatchId"), entry.Exception).Should().Be((2235, LogLevel.Error, "batch-7", failure));
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task CreateBatchAndGetBatch_BeforeTheNodeStarts_ThrowThatItIsNotRunning()
    {
        await using var node = JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)), configure: b => b.AddStepJobs(new StepLog()));

        await FluentActions.Awaiting(() => node.Client.CreateBatchAsync("b", [new BatchJob(new StepJob("a"))], ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
        await FluentActions.Awaiting(() => node.Client.GetBatchAsync("b", Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-19")]
    public void IJobClient_OffersNoWayToAddAJobToABatchThatExists()
    {
        var methods = typeof(IJobClient).GetMethods();

        methods.Where(m => m.Name.Contains("Batch", StringComparison.Ordinal)).Select(m => m.Name)
            .Should().BeEquivalentTo(["CreateBatchAsync", "GetBatchAsync"], "a batch is complete once created: there is no AddToBatch");
        methods.Where(m => m.GetParameters().Any(p => p.Name == "batchId")).Select(m => m.Name)
            .Should().Equal(["GetBatchAsync"], "only the read takes a batch's id");
        typeof(IJobClient).Assembly.GetExportedTypes().SelectMany(t => t.GetMethods())
            .Where(m => m.Name.Contains("AddToBatch", StringComparison.OrdinalIgnoreCase)).Should().BeEmpty();
    }

    private static (JobState? From, JobState To, JobTransitionReason Reason, string Node)[] Shape(IReadOnlyList<JobTransition> history) =>
        [.. history.Select(t => (t.From, t.To, t.Reason, t.Node))];
}

/// <summary>A job whose handler creates a batch of two step jobs and one OnBatchCompleted continuation, labelled after it.</summary>
public sealed record BatchingJob(string Label) : IJob;

public sealed class BatchingJobHandler(IJobClient client, CreatedLog log) : IJobHandler<BatchingJob>
{
    public async Task HandleAsync(BatchingJob job, JobContext ctx, CancellationToken ct)
    {
        var batch = await client.CreateBatchAsync(
            job.Label,
            [new BatchJob(new StepJob($"{job.Label}-1")), new BatchJob(new StepJob($"{job.Label}-2"))],
            [new BatchContinuation(new StepJob($"{job.Label}-c"), ContinuationCondition.OnBatchCompleted, ContinuationTesting.InElsewhere)],
            ct);
        foreach (var result in batch.Jobs.Concat(batch.Continuations))
        {
            log.Add(job.Label, result.JobId);
        }
    }
}
