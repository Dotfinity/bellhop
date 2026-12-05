using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Jobs;
using static Bellhop.Tests.Jobs.ContinuationTesting;

namespace Bellhop.Tests.Events;

/// <summary>
/// The events of continuations and chain steps: OnEnqueued once, when each is created, whatever state it is stored in;
/// none when its parent's outcome releases it; and OnCancelled for each one its parent's outcome cancels, on the node
/// that made the parent's transition, once the parent's own event has been raised.
/// </summary>
public sealed class ContinuationEventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-175")]
    public async Task EachContinuationAndChainStepCreated_RaisesOnEnqueuedOnce_OnTheCreatingNode_AndOneStoredCancelledThenRaisesOnCancelled()
    {
        var events = new EventLog();
        var clock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<OrderedObserver>(events));
        var enqueued = await MemoryJobs.InStateAsync(store, JobState.Enqueued, by => clock.Now += by);
        var succeeded = await MemoryJobs.InStateAsync(store, JobState.Succeeded, by => clock.Now += by);
        var cancelled = await MemoryJobs.InStateAsync(store, JobState.Cancelled, by => clock.Now += by);

        var awaiting = (await node.Client.ContinueWithAsync(enqueued, new StepJob("awaiting"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;
        var released = (await node.Client.ContinueWithAsync(succeeded, new StepJob("released"), ContinuationCondition.OnSuccess, InElsewhere, Ct)).JobId;
        var notMet = (await node.Client.ContinueWithAsync(succeeded, new StepJob("not-met"), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        var withCancelled = (await node.Client.ContinueWithAsync(cancelled, new StepJob("with-cancelled"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;
        var steps = await node.Client.ChainAsync([new ChainStep(new StepJob("a")), new ChainStep(new StepJob("b"))], Ct);

        foreach (var id in new[] { awaiting, released, steps[0].JobId, steps[1].JobId })
        {
            events.EventsOf(id).Should().Equal([("OnEnqueued", node.Id)], "job {0} is created once, whatever its state", id);
        }

        foreach (var id in new[] { notMet, withCancelled })
        {
            events.EventsOf(id).Should().Equal([("OnEnqueued", node.Id), ("OnCancelled", node.Id)], "job {0} is created, then stored cancelled", id);
        }

        var stored = events.Of(withCancelled).Single(e => e.Event == "OnCancelled").Job;
        (stored.JobName, stored.Queue, stored.Attempt).Should().Be(("StepJob", "default", 0));
        node.Logged("ContinuationCancelled").Select(e => e.Value("JobId")).Should().Equal(notMet, withCancelled);
    }

    [Theory]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AContinuationItsParentsOutcomeReleases_RaisesNoSecondOnEnqueued_AndNoContinuationIsCancelledByADeadLetter(bool deadLetter)
    {
        var clientEvents = new EventLog();
        var workerEvents = new EventLog();
        var log = new StepLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(log).AddObserver<OrderedObserver>(clientEvents));
        var p = (await client.Client.EnqueueAsync(new StepJob("p", FailTimes: deadLetter ? 1 : 0), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
        var releasedCondition = deadLetter ? ContinuationCondition.OnFailure : ContinuationCondition.OnSuccess;
        var released = (await client.Client.ContinueWithAsync(p, new StepJob("released"), releasedCondition, InElsewhere, Ct)).JobId;
        var completion = (await client.Client.ContinueWithAsync(p, new StepJob("completion"), ContinuationCondition.OnCompletion, InElsewhere, Ct)).JobId;
        var kept = deadLetter ? (await client.Client.ContinueWithAsync(p, new StepJob("kept"), ContinuationCondition.OnSuccess, InElsewhere, Ct)).JobId : null;

        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddStepJobs(log).AddObserver<OrderedObserver>(workerEvents));
        var finished = deadLetter ? "OnDeadLettered" : "OnSucceeded";
        await worker.RunUntilAsync(() => workerEvents.IndexOf($"{finished} done", p) >= 0, "the parent's outcome was raised");
        await SettleAsync(worker);

        (store.Job(released).State, store.Job(completion).State).Should().Be((JobState.Enqueued, JobState.Enqueued));
        foreach (var id in new[] { released, completion })
        {
            workerEvents.EventsOf(id).Should().BeEmpty("a release is no creation, so job {0} raises no OnEnqueued again", id);
            clientEvents.EventsOf(id).Should().Equal([("OnEnqueued", client.Id)]);
        }

        if (kept is not null)
        {
            store.Job(kept).State.Should().Be(JobState.Awaiting);
            workerEvents.EventsOf(kept).Should().BeEmpty();
        }

        workerEvents.All.Should().NotContain(e => e.Event == "OnCancelled", "a dead-letter or a success cancels nothing here");
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    public async Task ContinuationsCancelledByTheirParentsSuccess_RaiseOnCancelled_OnTheWorker_AfterTheParentsOnSucceeded()
    {
        var clientEvents = new EventLog();
        var workerEvents = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<OrderedObserver>(clientEvents));
        var p = (await client.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
        var notMet = (await client.Client.ContinueWithAsync(p, new StepJob("not-met"), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        var below = (await client.Client.ContinueWithAsync(notMet, new StepJob("below"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        await using var worker = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddStepJobs(new StepLog()).AddObserver<OrderedObserver>(workerEvents));
        await worker.RunUntilAsync(() => workerEvents.IndexOf("OnCancelled done", below) >= 0, "both continuations' cancellations were raised");

        workerEvents.ShouldHaveCancelledAfter("OnSucceeded", p, [(notMet, p), (below, notMet)], worker.Id);
        clientEvents.All.Should().NotContain(e => e.Event == "OnCancelled", "the client node made no transition of the parent");
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-173")]
    public async Task ContinuationsOfAParentWhoseRunIsCancelled_RaiseOnCancelled_OnTheWorker_AfterTheParentsOnCancelled()
    {
        var clientEvents = new EventLog();
        var workerEvents = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await JobNode.StartAsync(
            store, configure: b => b.AddStepJobs(new StepLog()).AddJob<TokenJob, TokenJobHandler>().AddObserver<OrderedObserver>(clientEvents));
        await using var worker = await JobNode.StartAsync(
            store,
            worker: true,
            configure: b => b.AddStepJobs(new StepLog()).AddJob<TokenJob, TokenJobHandler>().AddObserver<OrderedObserver>(workerEvents));
        var p = (await client.Client.EnqueueAsync(new TokenJob(), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct)).JobId;
        await worker.RunUntilAsync(() => store.Job(p).State == JobState.Processing, "the parent's handler runs");
        var c = (await client.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;
        var below = (await client.Client.ContinueWithAsync(c, new StepJob("below"), ContinuationCondition.OnFailure, ct: Ct)).JobId;

        (await client.Client.CancelAsync(p, Ct)).Should().Be(JobState.Processing, "a running job's cancellation is requested");
        store.Job(c).State.Should().Be(JobState.Awaiting, "a request moves nothing");
        await worker.RunUntilAsync(() => workerEvents.IndexOf("OnCancelled done", below) >= 0, "the run ended cancelled, and its continuations with it");

        workerEvents.ShouldHaveCancelledAfter("OnCancelled", p, [(c, p), (below, c)], worker.Id);
        clientEvents.All.Should().NotContain(e => e.Event == "OnCancelled");
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-134")]
    public async Task ContinuationsOfAParentAnOperatorCancels_RaiseOnCancelled_OnThatNode_BeforeTheCallReturns_AfterTheParentsOnCancelled()
    {
        var events = new EventLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddStepJobs(new StepLog()).AddObserver<OrderedObserver>(events));
        var p = (await node.Client.ScheduleAsync(new StepJob("p"), TimeSpan.FromDays(1), ct: Ct)).JobId;
        var steps = await node.Client.ChainAsync([new ChainStep(new StepJob("a")), new ChainStep(new StepJob("b"))], Ct);
        var c = (await node.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;
        var below = (await node.Client.ContinueWithAsync(c, new StepJob("below"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        (await node.Client.CancelAsync(p, Ct)).Should().Be(JobState.Cancelled);
        (await node.Client.CancelAsync(steps[0].JobId, Ct)).Should().Be(JobState.Cancelled);

        events.ShouldHaveCancelledAfter("OnCancelled", p, [(c, p), (below, c)], node.Id);
        events.ShouldHaveCancelledAfter("OnCancelled", steps[0].JobId, [(steps[1].JobId, steps[0].JobId)], node.Id);
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-173")]
    public async Task ContinuationsOfAParentCancelledByLeaseRecovery_RaiseOnCancelled_OnTheRecoveringNode_AfterTheParentsOnCancelled()
    {
        var events = new EventLog();
        var clock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);
        await using var node = await JobNode.StartAsync(
            store, worker: true, claims: false, configure: b => b.AddStepJobs(new StepLog()).AddObserver<OrderedObserver>(events));
        var p = (await node.Client.EnqueueAsync(new StepJob("p"), ct: Ct)).JobId;
        (await store.ClaimJobByIdAsync(p, "lost-node", TimeSpan.FromMinutes(1), Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        (await store.CancelJobAsync(p, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();
        var c = (await node.Client.ContinueWithAsync(p, new StepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;
        var below = (await node.Client.ContinueWithAsync(c, new StepJob("below"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;

        clock.Now += TimeSpan.FromMinutes(2);
        await node.RunUntilAsync(() => events.IndexOf("OnCancelled done", below) >= 0, "lease recovery cancelled the parent and its continuations");

        store.Job(p).State.Should().Be(JobState.Cancelled);
        events.ShouldHaveCancelledAfter("OnCancelled", p, [(c, p), (below, c)], node.Id);
    }

    // Gives an event raised after the last awaited condition time to arrive, before the test checks that none came.
    private static async Task SettleAsync(JobNode node)
    {
        for (var i = 0; i < 20; i++)
        {
            node.Clock.Advance(node.PollInterval);
            await Task.Delay(5, Ct);
        }
    }
}
