using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Jobs;
using static Bellhop.Tests.Jobs.ContinuationTesting;

namespace Bellhop.Tests.Events;

/// <summary>
/// The events of batches: OnEnqueued once for each member and batch continuation created, on the creating node, and none
/// when a batch's outcome releases a continuation; OnCancelled for each continuation a delete cancels, on the deleting
/// node; and the batch a delete or an operator's cancel moves, logged on that node.
/// </summary>
public sealed class BatchEventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-181")]
    public async Task EachMemberAndContinuationCreated_RaisesOnEnqueuedOnce_OnTheCreatingNode_AndARelease_RaisesNone()
    {
        var clientEvents = new EventLog();
        var workerEvents = new EventLog();
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log).AddObserver<RecordingObserver>(clientEvents));
        var holder = (await client.Client.EnqueueAsync(new StepJob("holder"), new EnqueueOptions { UniqueKey = "k", Queue = Elsewhere }, Ct)).JobId;
        clientEvents.All.Clear();
        var batch = await client.Client.CreateBatchAsync(
            "events",
            [new BatchJob(new StepJob("m1")), new BatchJob(new StepJob("m2")), new BatchJob(new StepJob("dup"), new EnqueueOptions { UniqueKey = "k" })],
            [new BatchContinuation(new StepJob("s"), ContinuationCondition.OnBatchSucceeded, InElsewhere),
                new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchCompleted, InElsewhere)],
            Ct);
        var allDuplicates = await client.Client.CreateBatchAsync(
            "all-duplicates",
            [new BatchJob(new StepJob("dup"), new EnqueueOptions { UniqueKey = "k" })],
            [new BatchContinuation(new StepJob("at-once"), ContinuationCondition.OnBatchSucceeded, InElsewhere)],
            Ct);

        var created = batch.Jobs.Take(2).Concat(batch.Continuations).Concat(allDuplicates.Continuations).Select(r => r.JobId).ToList();
        foreach (var id in created)
        {
            clientEvents.EventsOf(id).Should().Equal([("OnEnqueued", client.Id)], "job {0} is created once, whatever state it is stored in", id);
        }

        clientEvents.EventsOf(holder).Should().BeEmpty("a duplicate creates nothing");
        store.Job(allDuplicates.Continuations[0].JobId).State.Should().Be(JobState.Enqueued);

        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b => b.AddStepJobs(log).AddObserver<RecordingObserver>(workerEvents));
        await worker.RunUntilAsync(() => worker.Logged("BatchContinuationEnqueued").Count == 2, "the members succeeded and the batch released both");

        foreach (var id in batch.Continuations.Select(r => r.JobId))
        {
            store.Job(id).State.Should().Be(JobState.Enqueued);
            workerEvents.EventsOf(id).Should().BeEmpty("a release is no creation, so job {0} raises no OnEnqueued again", id);
            clientEvents.EventsOf(id).Should().Equal([("OnEnqueued", client.Id)]);
        }
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    public async Task ContinuationsADeleteCancels_RaiseOnCancelled_OnTheDeletingNode_BeforeTheCallReturns_AfterItsOwnLog()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var p = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
        var c = (await node.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;
        var d = (await node.Client.ContinueWithAsync(c, new StepJob("d"), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        events.All.Clear();

        (await node.Client.DeleteAsync(p, Ct)).Should().BeTrue();

        foreach (var id in new[] { c, d })
        {
            events.EventsOf(id).Should().Equal([("OnCancelled", node.Id)], "job {0} was cancelled by the delete", id);
        }

        events.Of(c).Single().Job.Should().Match<JobEvent>(e => e.JobName == "StepJob" && e.Queue == "default" && e.Attempt == 0);
        var entries = node.Logs.Entries.ToList();
        var deleted = entries.FindIndex(e => e.EventId.Name == "JobDeleted");
        var cancelled = entries.Where(e => e.EventId.Name == "ContinuationCancelled").ToList();
        cancelled.Select(e => e.Value("JobId")).Should().Equal(c, d);
        cancelled.Select(e => e.Value("ParentId")).Should().Equal(p, c);
        cancelled.Should().OnlyContain(e => entries.IndexOf(e) > deleted, "the cancellations are reported after the delete's own log");
    }

    [Theory]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-134")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeleteOrACancelThatEndsABatch_LogsTheBatchsMoveAndItsRelease_OnThatNode_AndRaisesNoOnEnqueued(bool delete)
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<RecordingObserver>(events));
        var batch = await node.Client.CreateBatchAsync(
            "ended",
            [new BatchJob(new StepJob("m1")), new BatchJob(new StepJob("m2"))],
            [new BatchContinuation(new StepJob("c"), ContinuationCondition.OnBatchCompleted)],
            Ct);
        var (m1, m2, c) = (batch.Jobs[0].JobId, batch.Jobs[1].JobId, batch.Continuations[0].JobId);
        var claim = (await store.ClaimJobByIdAsync(m1, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        await store.EndRunAsync(m1, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct);
        events.All.Clear();

        if (delete)
        {
            (await node.Client.DeleteAsync(m2, Ct)).Should().BeTrue();
        }
        else
        {
            (await node.Client.CancelAsync(m2, Ct)).Should().Be(JobState.Cancelled);
        }

        var moved = node.Logged("BatchStateChanged").Should().ContainSingle().Which;
        (moved.Value("BatchId"), moved.Value("State")).Should().Be((batch.BatchId, BatchState.Completed));
        node.Logged("BatchContinuationEnqueued").Single().Value("JobId").Should().Be(c);
        store.History(c)[^1].Node.Should().Be(node.Id);
        events.EventsOf(c).Should().BeEmpty("a release raises no event");
    }
}
