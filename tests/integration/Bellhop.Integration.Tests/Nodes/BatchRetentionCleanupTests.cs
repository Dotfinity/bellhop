using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Nodes.RetentionCleanupTests;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// The worker's retention cleanup and batches: a finished batch goes with its members once each is past its state's
/// retention, a requeue postpones it, a deleted member is skipped, every member removed is logged as a job removed by
/// retention, what awaited the batch or a member is cancelled and reported on the cleaning node, and batches are removed
/// whole, at most 500 members a call, with the same pause after a full call.
/// </summary>
public sealed class BatchRetentionCleanupTests
{
    private const string _memberQueue = "members";

    private static readonly DateTimeOffset _ = JobNode.Start;
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "INV-118")]
    public async Task WithDefaultRetention_ASucceededBatchGoesSevenDaysAfterItsMembers_AndACompletedOneOnceItsDeadLetterIsThirtyDaysOld()
    {
        var (store, storeClock) = NewStore();
        var completed = await CreateAsync(store, "completed", [("Report0", JobState.DeadLettered), ("PlainJob", JobState.Succeeded), ("BareJob", JobState.Cancelled)]);
        var succeeded = await CreateAsync(store, "succeeded", [("PlainJob", JobState.Succeeded), ("PlainJob", JobState.Succeeded)]);
        var own = (await store.CreateContinuationAsync(
            new NewJob("PlainJob", "{}", "continuations", parentId: completed.Members[0]), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
        (await store.GetBatchAsync(completed.Id, Ct))!.State.Should().Be(BatchState.Completed);
        (await store.GetBatchAsync(succeeded.Id, Ct))!.State.Should().Be(BatchState.Succeeded);
        var events = new EventLog();
        await using var node = await StartAsync(store, configure: b => b.AddObserver<RecordingObserver>(events));

        storeClock.Now = _.AddDays(7);
        await RunCleanupAsync(node);
        node.Logged("BatchRemoved").Should().BeEmpty("nothing has been finished for longer than 7 days yet");

        storeClock.Now = _.AddDays(7) + _second;
        await RunCleanupAsync(node);
        succeeded.Members.Should().OnlyContain(id => !Stored(store, id), "a succeeded batch's members go one by one, as any job");
        (await store.GetBatchAsync(succeeded.Id, Ct)).Should().BeNull("the batch record goes with the last of them");
        completed.Members.Should().OnlyContain(id => Stored(store, id), "a completed batch keeps its members while one is within its retention");
        var first = node.Logged("BatchRemoved").Should().ContainSingle().Which;
        (first.Value("BatchId"), first.Value("State"), first.Value("MemberCount")).Should().Be((succeeded.Id, BatchState.Succeeded, 0));

        storeClock.Now = _.AddDays(30);
        await RunCleanupAsync(node);
        (await store.GetBatchAsync(completed.Id, Ct)).Should().NotBeNull("a dead letter is kept 30 days");

        storeClock.Now = _.AddDays(30) + _second;
        await RunCleanupAsync(node);

        (await store.GetBatchAsync(completed.Id, Ct)).Should().BeNull();
        completed.Members.Should().OnlyContain(id => !Stored(store, id));
        var removed = node.Logged("BatchRemoved")[^1];
        (removed.EventId.Id, removed.Level, removed.Value("BatchId"), removed.Value("BatchName"), removed.Value("State"), removed.Value("MemberCount"), removed.Value("Node"))
            .Should().Be((2234, LogLevel.Information, completed.Id, "completed", BatchState.Completed, 3, node.Id));
        var deadLetter = node.Logged("RetentionDeadLetterRemoved").Should().ContainSingle("a dead-lettered member removed with its batch is logged as any dead letter").Which;
        (deadLetter.EventId.Id, deadLetter.Level, deadLetter.Value("JobId"), deadLetter.Value("JobName")).Should().Be((2140, LogLevel.Information, completed.Members[0], "Report0"));
        node.Logged("RetentionJobRemoved").Select(e => e.Value("JobId")).Should().Contain([completed.Members[1], completed.Members[2]]);

        var batchContinuation = completed.Continuations[0];
        (store.Job(batchContinuation).State, store.History(batchContinuation)[^1].Reason).Should().Be((JobState.Cancelled, JobTransitionReason.BatchRemoved));
        var cancelled = node.Logged("BatchContinuationCancelled").Should().ContainSingle().Which;
        (cancelled.EventId.Id, cancelled.Level, cancelled.Value("JobId"), cancelled.Value("JobName"), cancelled.Value("BatchId"))
            .Should().Be((2233, LogLevel.Information, batchContinuation, "PlainJob", completed.Id));
        (store.Job(own).State, store.History(own)[^1].Reason).Should().Be((JobState.Cancelled, JobTransitionReason.ParentRemoved));
        node.Logged("ContinuationCancelled").Select(e => e.Value("JobId")).Should().Equal(own);
        events.All.Where(e => e.Event == "OnCancelled").Select(e => (e.Job.JobId, e.Job.Node))
            .Should().BeEquivalentTo([(batchContinuation, node.Id), (own, node.Id)], "the node that removed the batch reports what it cancelled");
        var ran = node.Logged("RetentionCleanupRan")[^1];
        (ran.Value("Succeeded"), ran.Value("Cancelled"), ran.Value("DeadLettered")).Should().Be((1, 1, 1), "members removed with a batch are counted as jobs");
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-141")]
    public async Task ARequeuedMember_PostponesItsBatchsRemoval_UntilItIsPastItsRetentionFromItsNewFinish()
    {
        var (store, storeClock) = NewStore();
        var batch = await CreateAsync(store, "requeued", [("PlainJob", JobState.Succeeded), ("PlainJob", JobState.DeadLettered)]);
        var requeued = batch.Members[1];
        await using var node = await StartAsync(store);

        storeClock.Now = _.AddDays(29);
        (await node.Client.RequeueAsync(requeued, Ct)).Should().BeTrue();
        await EndAsync(store, requeued, JobState.DeadLettered);
        storeClock.Now = _.AddDays(30) + _second;
        await RunCleanupAsync(node);
        Stored(store, requeued).Should().BeTrue("the requeued member finished again a day ago");
        (await store.GetBatchAsync(batch.Id, Ct)).Should().NotBeNull();

        storeClock.Now = _.AddDays(29 + 30);
        await RunCleanupAsync(node);
        (await store.GetBatchAsync(batch.Id, Ct)).Should().NotBeNull();

        storeClock.Now = _.AddDays(29 + 30) + _second;
        await RunCleanupAsync(node);
        (await store.GetBatchAsync(batch.Id, Ct)).Should().BeNull();
        batch.Members.Should().OnlyContain(id => !Stored(store, id));
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-144")]
    public async Task ADeletedMember_IsSkipped_AndTheBatchGoesWithTheOthers()
    {
        var (store, storeClock) = NewStore();
        var creation = await store.CreateBatchAsync(
            new NewBatch("deleted", [new NewJob("PlainJob", "{}", _memberQueue, maxAttempts: 1), new NewJob("PlainJob", "{}", _memberQueue)], []), "client", Ct);
        var (kept, deleted) = (creation.Members[0].JobId, creation.Members[1].JobId);
        await using var node = await StartAsync(store);
        await EndAsync(store, kept, JobState.DeadLettered);
        (await node.Client.DeleteAsync(deleted, Ct)).Should().BeTrue();
        (await store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(BatchState.Completed, "a deleted member counts as finished");

        storeClock.Now = _.AddDays(30) + _second;
        await RunCleanupAsync(node);

        (await store.GetBatchAsync(creation.BatchId!, Ct)).Should().BeNull();
        node.Logged("BatchRemoved").Single().Value("MemberCount").Should().Be(1, "only the stored member is removed with it");
        node.Logged("RetentionDeadLetterRemoved").Single().Value("JobId").Should().Be(kept);
    }

    [Fact]
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-192")]
    public async Task EveryDeadLetteredMemberRemovedWithABatch_IsLoggedWithItsIdAndName_AndEveryOtherMemberAtDebug()
    {
        var (store, storeClock) = NewStore();
        var members = Enumerable.Range(0, 12).Select(i => ($"Report{i}", JobState.DeadLettered))
            .Concat(Enumerable.Range(0, 3).Select(_ => ("PlainJob", JobState.Succeeded)))
            .ToArray();
        var batch = await CreateAsync(store, "reports", members);
        storeClock.Now = _.AddDays(31);
        await using var node = await StartAsync(store);

        await RunCleanupAsync(node);

        var logged = node.Logged("RetentionDeadLetterRemoved");
        logged.Select(e => ((JobId)e.Value("JobId")!, (string)e.Value("JobName")!))
            .Should().BeEquivalentTo(batch.Members.Take(12).Select((id, i) => (id, $"Report{i}")), "every dead letter removed is logged with its id and name");
        logged.Should().AllSatisfy(e => (e.EventId.Id, e.Level, e.Value("Node")).Should().Be((2140, LogLevel.Information, node.Id)));
        var others = node.Logged("RetentionJobRemoved");
        others.Select(e => (JobId)e.Value("JobId")!).Should().BeEquivalentTo(batch.Members.Skip(12));
        others.Should().AllSatisfy(e => e.Level.Should().Be(LogLevel.Debug));
        node.Logged("BatchRemoved").Single().Value("MemberCount").Should().Be(15);
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-109")]
    public async Task MoreBatchesThanFitInOneCall_AreRemovedInCallsOfAtMost500_EachAfterAPauseOnTheNodesClock()
    {
        var (store, storeClock) = NewStore();
        var ids = new List<string>();
        for (var i = 0; i < RetentionCleanupDuty.BatchSize + 1; i++)
        {
            ids.Add((await CreateAsync(store, $"b{i}", [("PlainJob", JobState.DeadLettered)])).Id);
        }

        storeClock.Now = _.AddDays(31);
        var callStarts = new ConcurrentQueue<(DateTimeOffset At, int MaxCount)>();
        var observed = new ObservedStore(store);
        await using var node = JobNode.Create(observed, worker: true, claims: false, clock: _, recordTimers: true, configure: OtherPollInterval);
        observed.BeforeBatchCleanup = maxCount => callStarts.Enqueue((node.Clock.GetUtcNow(), maxCount));
        await node.Host.StartAsync(Ct);
        var pause = RetentionCleanupDuty.BatchPause;

        await Eventually.Async(() => node.Timers!.StartsOf(pause).Count == 1, "the pause after the full call started");
        observed.BatchCleanupCalls.Should().Be(1);
        node.Clock.Advance(pause - TimeSpan.FromTicks(1));
        await Task.Delay(50, Ct);
        observed.BatchCleanupCalls.Should().Be(1, "the next call waits for the whole pause");
        node.Clock.Advance(TimeSpan.FromTicks(1));
        await Eventually.Async(() => node.Timers!.StartsOf(pause).Count == 2, "the pause after the call that removed the rest started");
        observed.BatchCleanupCalls.Should().Be(2, "a call that removed something, full or not, is followed by a pause");
        node.Clock.Advance(pause);
        await Eventually.Async(() => observed.BatchCleanupCalls == 3, "a call found nothing more");
        await Task.Delay(50, Ct);

        observed.BatchCleanupCalls.Should().Be(3);
        observed.BatchCleanups.Select(call => call.Count).Should().Equal(500, 1, 0);
        observed.BatchCleanups.SelectMany(call => call).Select(r => r.Batch.Id).Should().Equal(ids, "each batch is removed once, lowest id first");
        node.Timers!.StartsOf(pause).Should().HaveCount(2, "each call that removed batches is followed by a pause, and the empty one ends the run");
        var starts = callStarts.ToList();
        starts.Should().OnlyContain(s => s.MaxCount == RetentionCleanupDuty.BatchSize);
        starts[1].At.Should().BeOnOrAfter(node.Timers.StartsOf(pause)[0] + pause);
        starts[2].At.Should().BeOnOrAfter(node.Timers.StartsOf(pause)[1] + pause);
        var ran = node.Logged("RetentionCleanupRan").Should().ContainSingle().Which;
        (ran.Value("DeadLettered"), ran.Value("Batches")).Should().Be((501, 3), "the jobs call, and the two batch calls that removed some");
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-109")]
    public async Task ABatchTooLargeForTheCallInProgress_IsTakenAloneByTheNext_AndOneLargerThan500_GoesWholeInOneCall()
    {
        var (store, storeClock) = NewStore();
        var sizes = new[] { 300, 300, 600 };
        var ids = new List<string>();
        foreach (var size in sizes)
        {
            ids.Add((await CreateAsync(store, $"size-{size}", [.. Enumerable.Range(0, size).Select(_ => ("PlainJob", JobState.DeadLettered))])).Id);
        }

        storeClock.Now = _.AddDays(31);
        var observed = new ObservedStore(store);
        await using var node = await StartAsync(observed);

        await RunCleanupAsync(node);

        observed.BatchCleanups.Take(4).Select(call => call.Select(r => (r.Batch.Id, r.Members.Count)))
            .Should().BeEquivalentTo(
                new[] { new[] { (ids[0], 300) }, [(ids[1], 300)], [(ids[2], 600)], [] },
                o => o.WithStrictOrdering(),
                "300 and 300 exceed 500, so each call takes one; 600 alone exceed it, and a call always takes one batch");
        node.Timers!.StartsOf(RetentionCleanupDuty.BatchPause).Should().HaveCount(3, "each of the three calls that removed a batch is followed by a pause, full or not");
        node.Logged("RetentionDeadLetterRemoved").Should().HaveCount(1200);
    }

    /// <summary>A batch whose members, each with its name, are ended at the store's current time in the given states.</summary>
    private static async Task<(string Id, IReadOnlyList<JobId> Members, IReadOnlyList<JobId> Continuations)> CreateAsync(
        InMemoryJobStore store, string name, IReadOnlyList<(string Name, JobState State)> members)
    {
        var creation = await store.CreateBatchAsync(
            new NewBatch(
                name,
                [.. members.Select(m => new NewJob(m.Name, "{}", _memberQueue, maxAttempts: 1))],
                [new NewBatchContinuation(new NewJob("PlainJob", "{}", "continuations"), ContinuationCondition.OnBatchSucceeded)]),
            "client",
            Ct);
        var ids = creation.Members.Select(c => c.JobId).ToList();
        for (var i = 0; i < members.Count; i++)
        {
            await EndAsync(store, ids[i], members[i].State);
        }

        return (creation.BatchId!, ids, [.. creation.Continuations.Select(c => c.JobId)]);
    }

    private static async Task EndAsync(InMemoryJobStore store, JobId id, JobState state)
    {
        if (state == JobState.Cancelled)
        {
            (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
            return;
        }

        var claimed = (await store.ClaimJobByIdAsync(id, DeadLetters.Node, DeadLetters.Lease, Ct)).Claimed!;
        var ended = state == JobState.Succeeded
            ? await store.EndRunAsync(id, claimed.LeaseToken, DeadLetters.Node, RunOutcome.Succeeded(), Ct)
            : await store.EndRunAsync(id, claimed.LeaseToken, DeadLetters.Node, RunOutcome.Failed(DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted), Ct);
        ended.Should().NotBeNull();
        store.Job(id).State.Should().Be(state);
    }
}
