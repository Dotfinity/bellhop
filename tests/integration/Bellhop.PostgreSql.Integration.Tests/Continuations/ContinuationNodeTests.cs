using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Continuations;

/// <summary>
/// Continuations and chains on real nodes on PostgreSQL: a client node adds them, and a worker node on a store of its
/// own runs the parents, as two processes would. Released continuations go to a queue no worker drains, so they stay
/// enqueued where the test can see them.
/// </summary>
public sealed class ContinuationNodeTests(PostgresServer server)
{
    private static readonly EnqueueOptions _inElsewhere = new() { Queue = "elsewhere" };

    private static readonly EnqueueOptions _oneAttempt = new() { MaxAttempts = 1 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-108")]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "TECH-37")]
    public async Task Scn108_AnOnFailureContinuation_IsEnqueued_WhenItsParentIsDeadLettered()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var p = (await nodes.Client.Client.EnqueueAsync(new ContinuationStepJob("p", FailTimes: 1), _oneAttempt, Ct)).JobId;
        var c = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("c"), ContinuationCondition.OnFailure, _inElsewhere, Ct)).JobId;
        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting);

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(p)).State == JobState.DeadLettered, "p was claimed and dead-lettered");

        ((await nodes.JobAsync(p)).State, (await nodes.JobAsync(c)).State).Should().Be((JobState.DeadLettered, JobState.Enqueued));
        var released = (await nodes.HistoryAsync(c))[^1];
        (released.From, released.To, released.Reason, released.Node)
            .Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentDeadLettered, worker.Id));
    }

    [Fact]
    [Trait("Req", "SCN-109")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "TECH-37")]
    public async Task Scn109_AnOnSuccessContinuation_IsNeverEnqueued_WhenItsParentIsDeadLettered()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var p = (await nodes.Client.Client.EnqueueAsync(new ContinuationStepJob("p", FailTimes: 1), _oneAttempt, Ct)).JobId;
        var c = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(p)).State == JobState.DeadLettered, "p was claimed and dead-lettered");
        await worker.RunPromotionAsync();
        await worker.RunRecoveryAsync();

        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting, "an OnSuccess continuation is released only by its parent's success");
        (await nodes.HistoryAsync(c)).Should().ContainSingle().Which.To.Should().Be(JobState.Awaiting);
        nodes.Runs.Of("c").Should().Be(0, "it never ran");
    }

    [Fact]
    [Trait("Req", "SCN-118")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-37")]
    public async Task Scn118_CancellingAScheduledParent_CancelsItsOnCompletionContinuation_WhichIsNeverEnqueued()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var p = (await nodes.Client.Client.ScheduleAsync(new ContinuationStepJob("p"), TimeSpan.FromDays(1), ct: Ct)).JobId;
        var c = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("c"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;
        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting);

        (await nodes.Client.Client.CancelAsync(p, Ct)).Should().Be(JobState.Cancelled);

        ((await nodes.JobAsync(p)).State, (await nodes.JobAsync(c)).State).Should().Be((JobState.Cancelled, JobState.Cancelled));
        (await nodes.HistoryAsync(c)).Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created), (JobState.Awaiting, JobState.Cancelled, JobTransitionReason.ParentCancelled));
    }

    [Fact]
    [Trait("Req", "SCN-121")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public async Task Scn121_RequeuingADeadLetteredChainStep_RevivesTheChain_WithoutTheOperatorTouchingTheNextStep()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var steps = await nodes.Client.Client.ChainAsync(
            [new ChainStep(new ContinuationStepJob("import", FailTimes: 1), _oneAttempt), new ChainStep(new ContinuationStepJob("report"), _inElsewhere)],
            Ct);
        var (import, report) = (steps[0].JobId, steps[1].JobId);
        ((await nodes.JobAsync(import)).State, (await nodes.JobAsync(report)).State).Should().Be((JobState.Enqueued, JobState.Awaiting));

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(import)).State == JobState.DeadLettered, "import threw and was dead-lettered");
        (await nodes.JobAsync(report)).State.Should().Be(JobState.Awaiting, "a dead-lettered step leaves the rest of the chain awaiting");

        (await nodes.Client.Client.RequeueAsync(import, Ct)).Should().BeTrue();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(import)).State == JobState.Succeeded, "import was claimed again and succeeded");

        (await nodes.JobAsync(report)).State.Should().Be(JobState.Enqueued);
        var released = (await nodes.HistoryAsync(report))[^1];
        (released.From, released.To, released.Reason, released.Node)
            .Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentSucceeded, worker.Id));
        nodes.Runs.Of("import").Should().Be(2);
    }

    [Fact]
    [Trait("Req", "SCN-123")]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public async Task Scn123_AContinuationOfAParentRemovedByRetention_IsRefused_NamingTheParent_AndNothingIsStored()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var j1 = await PostgresJobs.InStateAsync(nodes.Db, nodes.Reader, JobState.Succeeded);
        await nodes.Db.ExecuteAsync($"UPDATE bellhop.job_transitions SET at = at - interval '8 days' WHERE job_id = {PostgresJobs.Number(j1)}");
        var week = TimeSpan.FromDays(7);
        (await nodes.Reader.RemoveExpiredJobsAsync(week, week, week, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).Should().Equal(j1);

        var add = () => nodes.Client.Client.ContinueWithAsync(j1, new ContinuationStepJob("c"), ContinuationCondition.OnSuccess, ct: Ct);

        var refused = (await add.Should().ThrowAsync<ParentJobNotFoundException>()).Which;
        refused.ParentId.Should().Be(j1);
        refused.Message.Should().Contain(j1.Value);
        (await nodes.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0, "nothing is stored");
        nodes.ClientEvents.All.Should().BeEmpty("no job was created");
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "TECH-37")]
    public async Task AParentsSuccessOnTheWorkerNode_RaisesOnCancelledForItsOnFailureContinuation_OnThatNodeOnly_Once_AfterTheCommit()
    {
        await using var nodes = await ContinuationNodes.CreateAsync(server);
        var p = (await nodes.Client.Client.EnqueueAsync(new ContinuationStepJob("p"), ct: Ct)).JobId;
        var notMet = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("not-met"), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        var below = (await nodes.Client.Client.ContinueWithAsync(notMet, new ContinuationStepJob("below"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(
            () => Task.FromResult(nodes.WorkerEvents.Of(below).Count > 0), "the worker raised the continuations' cancellations");
        await worker.RunRecoveryAsync();

        foreach (var id in new[] { notMet, below })
        {
            nodes.WorkerEvents.Of(id).Should().Equal(
                [("OnCancelled", worker.Id, (JobState?)JobState.Cancelled)],
                "job {0} is cancelled by the worker's write, raised once there, and read cancelled by another session as it is raised", id);
            nodes.ClientEvents.Of(id).Should().Equal([("OnEnqueued", nodes.Client.Id, (JobState?)JobState.Awaiting)], "the client only created it");
        }

        var order = nodes.WorkerEvents.All.Select(e => (e.Event, e.JobId)).ToList();
        order.IndexOf(("OnCancelled", notMet)).Should().BeGreaterThan(order.IndexOf(("OnSucceeded", p)), "the parent's own event comes first");
        order.IndexOf(("OnCancelled", below)).Should().BeGreaterThan(order.IndexOf(("OnCancelled", notMet)));
        nodes.ClientEvents.All.Should().NotContain(e => e.Event == "OnCancelled", "the client node made no transition of the parent");
    }
}
