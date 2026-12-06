using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Tests.Continuations;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Batches;

/// <summary>
/// Batches on real nodes on PostgreSQL: a client node creates them, and worker nodes on stores of their own run the
/// members, as separate processes would. Batch continuations go to a queue no worker drains, so a released one stays
/// enqueued where the test can see it. Each event is recorded with the job's state as another session reads it while
/// the event is raised, so an event raised before its write committed would show the state from before.
/// </summary>
public sealed class BatchNodeTests(PostgresServer server)
{
    private static readonly EnqueueOptions _inElsewhere = new() { Queue = "elsewhere" };

    private static readonly EnqueueOptions _oneAttempt = new() { MaxAttempts = 1 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-114")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "TECH-37")]
    public async Task Scn114_ABatchWhoseMembersSucceedOnTwoWorkerNodes_IsSucceeded_AndItsContinuationIsEnqueuedExactlyOnce()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);

        // One slot each, and both idle when the members are stored, so each worker is as likely as the other to run one.
        var workers = new[] { await nodes.StartWorkerAsync(concurrency: 1), await nodes.StartWorkerAsync(concurrency: 1) }.Select(w => w.Id).ToList();
        var batch = await nodes.Client.Client.CreateBatchAsync(
            "scn-114",
            [new BatchJob(new ContinuationStepJob("j1")), new BatchJob(new ContinuationStepJob("j2"))],
            [new BatchContinuation(new ContinuationStepJob("c"), ContinuationCondition.OnBatchSucceeded, _inElsewhere)],
            Ct);
        var (j1, j2, c) = (batch.Jobs[0].JobId, batch.Jobs[1].JobId, batch.Continuations[0].JobId);

        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(c)).State == JobState.Enqueued, "j1 and j2 succeeded and c was released");

        var b = await nodes.Client.Client.GetBatchAsync(batch.BatchId, Ct);
        (b!.State, b.Name, b.MemberCount).Should().Be((BatchState.Succeeded, "scn-114", 2));
        var succeededBy = new List<string>();
        foreach (var (member, label) in new[] { (j1, "j1"), (j2, "j2") })
        {
            var history = await nodes.HistoryAsync(member);
            history.Select(t => t.Reason).Should().Equal(JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
            workers.Should().Contain(history[^1].Node, "a worker node ran {0}", label);
            succeededBy.Add(history[^1].Node);
            (nodes.Runs.Of(label), nodes.Runs.BatchOf(label)).Should().Be((1, batch.BatchId), "{0} ran once, with its batch's id in its context", label);
        }

        var cHistory = await nodes.HistoryAsync(c);
        cHistory.Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created), (JobState.Awaiting, JobState.Enqueued, JobTransitionReason.BatchSucceeded));
        cHistory[0].Node.Should().Be(nodes.Client.Id);
        succeededBy.Should().Contain(cHistory[1].Node, "the success of the member that finished last released c");
        nodes.Runs.Of("c").Should().Be(0, "its queue is not drained, so it stays enqueued");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"j1 succeeded on worker {workers.IndexOf(succeededBy[0]) + 1}, j2 on worker {workers.IndexOf(succeededBy[1]) + 1}");
    }

    [Fact]
    [Trait("Req", "SCN-119")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    public async Task Scn119_ACompletedBatch_IsUpgradedOnTwoWorkerNodes_OnceItsDeadLetteredMemberIsRequeuedAndSucceeds_AndItsContinuationIsEnqueuedOnce()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var batch = await nodes.Client.Client.CreateBatchAsync(
            "scn-119",
            [new BatchJob(new ContinuationStepJob("j1"), _oneAttempt), new BatchJob(new ContinuationStepJob("j2", FailTimes: 1), _oneAttempt)],
            [new BatchContinuation(new ContinuationStepJob("c"), ContinuationCondition.OnBatchSucceeded, _inElsewhere)],
            Ct);
        var (j2, c) = (batch.Jobs[1].JobId, batch.Continuations[0].JobId);
        await nodes.StartWorkerAsync(concurrency: 1);
        await nodes.StartWorkerAsync(concurrency: 1);

        await nodes.RunUntilAsync(
            async () => (await nodes.Reader.GetBatchAsync(batch.BatchId, Ct))!.State == BatchState.Completed, "j1 succeeded, j2 was dead-lettered and the batch completed");
        (await nodes.JobAsync(j2)).State.Should().Be(JobState.DeadLettered);
        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting, "a completed batch can still succeed");

        (await nodes.Client.Client.RequeueAsync(j2, Ct)).Should().BeTrue();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(c)).State == JobState.Enqueued, "j2 ran again, succeeded, and the batch was upgraded");

        (await nodes.Client.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Succeeded);
        nodes.Runs.Of("j2").Should().Be(2);
        var released = await nodes.HistoryAsync(c);
        released.Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created), (JobState.Awaiting, JobState.Enqueued, JobTransitionReason.BatchSucceeded));
        released[1].Node.Should().Be((await nodes.HistoryAsync(j2))[^1].Node, "j2's success released it");
    }

    [Fact]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    public async Task MembersWhoseHandlersReturnAResult_CompleteTheirBatch_AndTheirResultsAreKept()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server, bellhop => bellhop.AddResultJobs());
        var batch = await nodes.Client.Client.CreateBatchAsync(
            "with-results",
            [new BatchJob(new PointResultJob(1, 2)), new BatchJob(new PointResultJob(3, 4))],
            [new BatchContinuation(new ContinuationStepJob("c"), ContinuationCondition.OnBatchCompleted, _inElsewhere)],
            Ct);
        var c = batch.Continuations[0].JobId;
        await nodes.StartWorkerAsync();

        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(c)).State == JobState.Enqueued, "both members returned their results and c was released");

        (await nodes.Client.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Succeeded);
        (await nodes.Client.Client.GetResultAsync<ResultPoint>(batch.Jobs[0].JobId, Ct)).Should().Be(new ResultPoint(1, 2));
        (await nodes.Client.Client.GetResultAsync<ResultPoint>(batch.Jobs[1].JobId, Ct)).Should().Be(new ResultPoint(3, 4));
        (await nodes.HistoryAsync(c)).Select(t => (t.To, t.Reason)).Should().Equal(
            [(JobState.Awaiting, JobTransitionReason.Created), (JobState.Enqueued, JobTransitionReason.BatchSucceeded)],
            "an OnBatchCompleted continuation is released by its batch's success too, once");
    }

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    public async Task DeletingAMember_RaisesOnCancelledForTheContinuationsItCancelled_OnTheDeletingNodeOnly_Once_AfterTheCommit()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var client = nodes.Client.Client;
        var batch = await client.CreateBatchAsync(
            "deleted",
            [new BatchJob(new ContinuationStepJob("m"))],
            [new BatchContinuation(new ContinuationStepJob("on-succeeded"), ContinuationCondition.OnBatchSucceeded, _inElsewhere),
                new BatchContinuation(new ContinuationStepJob("on-completed"), ContinuationCondition.OnBatchCompleted, _inElsewhere)],
            Ct);
        var (member, onSucceeded, onCompleted) = (batch.Jobs[0].JobId, batch.Continuations[0].JobId, batch.Continuations[1].JobId);
        var own = (await client.ContinueWithAsync(member, new ContinuationStepJob("own"), ContinuationCondition.OnSuccess, _inElsewhere, Ct)).JobId;
        var below = (await client.ContinueWithAsync(own, new ContinuationStepJob("below"), ContinuationCondition.OnCompletion, _inElsewhere, Ct)).JobId;

        (await client.DeleteAsync(member, Ct)).Should().BeTrue();

        foreach (var (id, reason) in new[] { (own, JobTransitionReason.ParentRemoved), (below, JobTransitionReason.ParentCancelled) })
        {
            nodes.ClientEvents.Of(id).Should().Equal(
                [("OnEnqueued", nodes.Client.Id, (JobState?)JobState.Awaiting), ("OnCancelled", nodes.Client.Id, (JobState?)JobState.Cancelled)],
                "job {0} is cancelled by the client's delete, raised once there, and read cancelled by another session as it is raised", id);
            (await nodes.HistoryAsync(id))[^1].Reason.Should().Be(reason);
        }

        var order = nodes.ClientEvents.All.Select(e => (e.Event, e.JobId)).ToList();
        order.IndexOf(("OnCancelled", below)).Should().BeGreaterThan(order.IndexOf(("OnCancelled", own)), "a continuation is reported after the one it continues");
        (await client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Completed, "its only member was deleted");
        ((await nodes.JobAsync(onCompleted)).State, (await nodes.JobAsync(onSucceeded)).State).Should().Be((JobState.Enqueued, JobState.Awaiting));
        nodes.ClientEvents.Of(onCompleted).Should().Equal([("OnEnqueued", nodes.Client.Id, (JobState?)JobState.Awaiting)], "a release raises no event");
        nodes.WorkerEvents.All.Should().BeEmpty("no worker node ran");
    }

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "INV-118")]
    [Trait("Req", "TECH-37")]
    public async Task ABatchRemovedByAWorkersCleanup_RaisesOnCancelledForWhatAwaitedItOrItsMember_OnThatNodeOnly_Once_AfterTheCommit()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var client = nodes.Client.Client;
        var batch = await client.CreateBatchAsync(
            "removed",
            [new BatchJob(new ContinuationStepJob("m", FailTimes: 1), _oneAttempt)],
            [new BatchContinuation(new ContinuationStepJob("on-succeeded"), ContinuationCondition.OnBatchSucceeded, _inElsewhere)],
            Ct);
        var (member, onSucceeded) = (batch.Jobs[0].JobId, batch.Continuations[0].JobId);
        var own = (await client.ContinueWithAsync(member, new ContinuationStepJob("own"), ContinuationCondition.OnSuccess, _inElsewhere, Ct)).JobId;
        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(
            async () => (await nodes.Reader.GetBatchAsync(batch.BatchId, Ct))!.State == BatchState.Completed, "m was dead-lettered and the batch completed");

        // Past RetentionDeadLettered's 30 days by the store's clock, which retention reads.
        await nodes.Db.ExecuteAsync("UPDATE bellhop.job_transitions SET at = at - interval '31 days'");
        await nodes.Db.ExecuteAsync("UPDATE bellhop.jobs SET created_at = created_at - interval '31 days'");
        // The duty reports what it cancelled once its removal has committed, so the batch is gone before the events come.
        await nodes.RunUntilAsync(
            async () => await nodes.Reader.GetBatchAsync(batch.BatchId, Ct) is null && nodes.WorkerEvents.Of(onSucceeded).Count > 0 && nodes.WorkerEvents.Of(own).Count > 0,
            "the worker's cleanup removed the batch and reported what it cancelled",
            RetentionCleanupDuty.Interval);

        (await nodes.Reader.GetJobAsync(member, Ct)).Should().BeNull("the member goes with its batch");
        foreach (var (id, reason) in new[] { (onSucceeded, JobTransitionReason.BatchRemoved), (own, JobTransitionReason.ParentRemoved) })
        {
            nodes.WorkerEvents.Of(id).Should().Equal(
                [("OnCancelled", worker.Id, (JobState?)JobState.Cancelled)],
                "job {0} is cancelled by the worker's removal, raised once there, and read cancelled by another session as it is raised", id);
            nodes.ClientEvents.Of(id).Should().Equal([("OnEnqueued", nodes.Client.Id, (JobState?)JobState.Awaiting)], "the client only created it");
            var last = (await nodes.HistoryAsync(id))[^1];
            (last.To, last.Reason, last.Node).Should().Be((JobState.Cancelled, reason, worker.Id));
        }

        var removed = worker.Logged("BatchRemoved").Should().ContainSingle().Which;
        (removed.Value("BatchId"), removed.Value("MemberCount"), removed.Value("Node")).Should().Be((batch.BatchId, 1, worker.Id));
        worker.Logged("RetentionDeadLetterRemoved").Should().ContainSingle("the dead-lettered member removed with its batch is logged")
            .Which.Value("JobId").Should().Be(member);
    }
}
