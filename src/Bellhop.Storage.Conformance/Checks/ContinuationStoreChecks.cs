using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Continuations and chains checked the same way on every store: each store's tests call these with its own
/// <see cref="ContinuationStore"/>, empty and with its schema in place. The expected outcomes are written out here
/// rather than taken from the rules the stores share, so a rule that drifts from the contract fails on both.
/// </summary>
internal static class ContinuationStoreChecks
{
    /// <summary>How a parent reaches its outcome, by each store member that can finish a job.</summary>
    public enum Outcome
    {
        /// <summary>EndRunAsync with a success.</summary>
        Succeeded = 0,

        /// <summary>EndRunAsync with a failure at the last attempt, without a retry.</summary>
        AttemptsExhausted = 1,

        /// <summary>EndRunAsync with a failure when the retry policy declined a retry.</summary>
        RetryDeclined = 2,

        /// <summary>EndRunAsync with a permanent failure.</summary>
        PermanentFailure = 3,

        /// <summary>EndRunAsync with a failure for an attempt that timed out, without a retry.</summary>
        Timeout = 4,

        /// <summary>RecoverExpiredLeasesAsync, for a lost run at the last attempt.</summary>
        RecoveredAtLastAttempt = 5,

        /// <summary>CancelJobAsync of a scheduled parent.</summary>
        CancelledScheduled = 6,

        /// <summary>CancelJobAsync of an enqueued parent.</summary>
        CancelledEnqueued = 7,

        /// <summary>CancelJobAsync of an awaiting parent, itself a continuation.</summary>
        CancelledAwaiting = 8,

        /// <summary>CancelJobAsync of a parent that failed and waits for its retry.</summary>
        CancelledFailed = 9,

        /// <summary>CancelJobAsync of an unroutable parent.</summary>
        CancelledUnroutable = 10,

        /// <summary>A cancellation request, then EndRunAsync by the node running the parent.</summary>
        CancelledWhileProcessing = 11,

        /// <summary>A cancellation request, then RecoverExpiredLeasesAsync once the run is lost.</summary>
        CancelledByRecovery = 12,
    }

    /// <summary>How a parent id comes to name no stored job.</summary>
    public enum MissingParent
    {
        NeverExisted = 0,
        Deleted = 1,
        RemovedByRetention = 2,
    }

    public static readonly ImmutableArray<ContinuationCondition> Conditions =
        [ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion];

    public static readonly ImmutableArray<JobState> UnfinishedParentStates =
        [JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Awaiting, JobState.Unroutable];

    public static readonly ImmutableArray<JobState> FinishedParentStates = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesItAsync(
        ContinuationStore s, JobState parentState, ContinuationCondition condition)
    {
        var parent = await s.CreateAsync(parentState);

        var creation = await s.AddAsync(parent, condition);

        (creation!.Outcome, creation.State).Should().Be((JobCreationOutcome.Created, (JobState?)JobState.Awaiting));
        var child = await s.JobAsync(creation.JobId);
        (child.State, child.ParentId, child.ContinuationCondition, child.Queue, child.Attempt)
            .Should().Be((JobState.Awaiting, (JobId?)parent, (ContinuationCondition?)condition, ContinuationStore.ChildQueue, 0));
        Shape(await s.HistoryAsync(child.Id)).Should().Equal((null, JobState.Awaiting, JobTransitionReason.Created, ContinuationStore.Client));

        (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct)).Should().BeNull("an awaiting job is never claimed");
        (await s.Store.ClaimJobByIdAsync(child.Id, "node-b", ContinuationStore.Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued);
        (await s.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-b", Ct)).Promoted.Should().NotContain(child.Id);
        (await s.JobAsync(child.Id)).State.Should().Be(JobState.Awaiting);
        (await s.JobAsync(parent)).State.Should().Be(parentState, "adding a continuation leaves its parent as it was");
    }

    public static async Task AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsConditionAsync(
        ContinuationStore s, Outcome outcome, ContinuationCondition condition)
    {
        var (parent, finish, node) = await PrepareAsync(s, outcome);
        var child = await s.AddAwaitingAsync(parent, condition);

        var resolved = await finish();

        var parentState = (await s.JobAsync(parent)).State;
        parentState.Should().Be(FinishedState(outcome));
        var parentFinished = (await s.HistoryAsync(parent))[^1];
        var job = await s.JobAsync(child);
        if (Expected(parentState, condition) is not { } expected)
        {
            job.State.Should().Be(JobState.Awaiting, "a dead-lettered parent can still be requeued and succeed");
            (await s.HistoryAsync(child)).Should().ContainSingle("nothing moved it");
            resolved.Should().BeEmpty();
            return;
        }

        job.State.Should().Be(expected.State);
        var moved = (await s.HistoryAsync(child))[^1];
        (moved.From, moved.To, moved.Reason, moved.Node, moved.At)
            .Should().Be((JobState.Awaiting, expected.State, expected.Reason, node, parentFinished.At), "the parent's write moved it");
        resolved.Should().ContainSingle().Which.Should().BeEquivalentTo(job, "the write reports the continuation as it left it");
        var claimed = await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct);
        (claimed?.Job.Id).Should().Be(expected.State == JobState.Enqueued ? child : null, "only an enqueued continuation can be claimed");
    }

    public static async Task AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothingAsync(
        ContinuationStore s, ContinuationCondition condition)
    {
        var (retrying, claim) = await s.ProcessingAsync();
        var waitsForTheRetry = await s.AddAwaitingAsync(retrying, condition);

        var retried = (await s.Store.EndRunAsync(retrying, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct))?.Continuations;

        retried.Should().NotBeNull();
        retried!.Jobs.Should().BeEmpty("a failed attempt that will be retried is not an outcome");
        (await s.JobAsync(waitsForTheRetry)).State.Should().Be(JobState.Awaiting);

        var (lost, staleClaim) = await s.ProcessingAsync();
        var waitsForTheNextAttempt = await s.AddAwaitingAsync(lost, condition);
        await s.ExpireLeaseAsync(lost);

        var recovery = await s.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct);

        recovery.Select(j => (j.Id, j.State)).Should().Equal((lost, JobState.Enqueued));
        recovery.Continuations.Jobs.Should().BeEmpty("a job taken back for another attempt has no outcome yet");
        (await s.Store.EndRunAsync(lost, staleClaim.LeaseToken, "lost-node", RunOutcome.Succeeded(), Ct))
            .Should().BeNull("a run that lost its lease cannot complete its job");
        (await s.JobAsync(waitsForTheNextAttempt)).State.Should().Be(JobState.Awaiting);
        (await s.HistoryAsync(waitsForTheNextAttempt)).Should().ContainSingle();
    }

    public static async Task AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinishedAsync(
        ContinuationStore s, JobState parentState, ContinuationCondition condition)
    {
        var parent = await s.CreateAsync(parentState);
        var (state, reason) = Expected(parentState, condition) ?? (JobState.Awaiting, JobTransitionReason.Created);

        var creation = await s.AddAsync(parent, condition);

        (creation!.Outcome, creation.State).Should().Be((JobCreationOutcome.Created, (JobState?)state));
        var child = await s.JobAsync(creation.JobId);
        (child.State, child.ParentId, child.ContinuationCondition).Should().Be((state, (JobId?)parent, (ContinuationCondition?)condition));
        Shape(await s.HistoryAsync(child.Id)).Should().Equal(
            [(null, state, reason, ContinuationStore.Client)], "its one transition, from no state, carries the reason its parent's outcome gives");
        var claimed = await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct);
        (claimed?.Job.Id).Should().Be(state == JobState.Enqueued ? child.Id : null);
    }

    public static async Task AnOnSuccessContinuationOfADeadLetteredParent_IsResolvedByWhatTheRequeuedParentDoesAsync(
        ContinuationStore s, bool addedAfterTheDeadLetter, bool requeuedParentSucceeds)
    {
        var (parent, claim) = await s.ProcessingAsync(maxAttempts: 1);
        JobId? before = addedAfterTheDeadLetter ? null : await s.AddAwaitingAsync(parent, ContinuationCondition.OnSuccess);
        var deadLettered = (await s.Store.EndRunAsync(parent, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted), Ct))?.Continuations;
        deadLettered!.Jobs.Should().BeEmpty();
        var child = before ?? await s.AddAwaitingAsync(parent, ContinuationCondition.OnSuccess);

        (await s.Store.RequeueJobAsync(parent, "operator", JobState.DeadLettered, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await s.JobAsync(child)).State.Should().Be(JobState.Awaiting, "a requeue is not an outcome");

        ResolvedContinuations resolved;
        string node;
        if (requeuedParentSucceeds)
        {
            var again = await s.ClaimAsync(parent);
            resolved = (await s.Store.EndRunAsync(parent, again.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations;
            node = "runner";
        }
        else
        {
            resolved = (await s.Store.CancelJobAsync(parent, "operator", Ct))!.Continuations;
            node = "operator";
        }

        var (state, reason) = requeuedParentSucceeds
            ? (JobState.Enqueued, JobTransitionReason.ParentSucceeded)
            : (JobState.Cancelled, JobTransitionReason.ParentCancelled);
        resolved.Jobs.Select(j => (j.Id, j.State)).Should().Equal((child, state));
        Shape(await s.HistoryAsync(child)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created, ContinuationStore.Client), (JobState.Awaiting, state, reason, node));
    }

    public static async Task ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWriteAsync(ContinuationStore s)
    {
        var steps = await s.Store.CreateChainAsync([ContinuationStore.Child(), ContinuationStore.Child(), ContinuationStore.Child()], ContinuationStore.Client, Ct);
        var (a, b, c) = (steps[0].JobId, steps[1].JobId, steps[2].JobId);

        var cancellation = await s.Store.CancelJobAsync(a, "operator", Ct);

        (cancellation!.Changed, cancellation.Job.State).Should().Be((true, JobState.Cancelled));
        cancellation.Continuations.Jobs.Select(j => (j.Id, j.State)).Should().Equal(
            [(b, JobState.Cancelled), (c, JobState.Cancelled)], "each step is listed after the step it continues");
        foreach (var later in new[] { b, c })
        {
            Shape(await s.HistoryAsync(later)).Should().Equal(
                (null, JobState.Awaiting, JobTransitionReason.Created, ContinuationStore.Client),
                (JobState.Awaiting, JobState.Cancelled, JobTransitionReason.ParentCancelled, "operator"));
        }

        (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct)).Should().BeNull("no step of the chain is left to run");
    }

    public static async Task ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinuesAsync(ContinuationStore s)
    {
        var root = await s.CreateAsync(JobState.Enqueued);
        var b = await s.AddAwaitingAsync(root, ContinuationCondition.OnSuccess);
        var c = await s.AddAwaitingAsync(root, ContinuationCondition.OnFailure);
        var d = await s.AddAwaitingAsync(root, ContinuationCondition.OnCompletion);
        var e = await s.AddAwaitingAsync(b, ContinuationCondition.OnSuccess);
        var f = await s.AddAwaitingAsync(b, ContinuationCondition.OnFailure);
        var g = await s.AddAwaitingAsync(e, ContinuationCondition.OnCompletion);
        var h = await s.AddAwaitingAsync(d, ContinuationCondition.OnSuccess);
        var parents = new Dictionary<JobId, JobId> { [b] = root, [c] = root, [d] = root, [e] = b, [f] = b, [g] = e, [h] = d };

        var cancellation = await s.Store.CancelJobAsync(root, "operator", Ct);

        var listed = cancellation!.Continuations.Jobs.Select(j => j.Id).ToList();
        listed.Should().BeEquivalentTo(parents.Keys, "every awaiting job below the cancelled one goes with it");
        foreach (var (child, parent) in parents)
        {
            if (parent != root)
            {
                listed.IndexOf(child).Should().BeGreaterThan(listed.IndexOf(parent), "{0} continues {1}", child, parent);
            }

            var last = (await s.HistoryAsync(child))[^1];
            (last.From, last.To, last.Reason, last.Node).Should().Be(
                (JobState.Awaiting, JobState.Cancelled, JobTransitionReason.ParentCancelled, "operator"), "job {0}", child);
        }
    }

    public static async Task AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithItAsync(
        ContinuationStore s)
    {
        var (parent, claim) = await s.ProcessingAsync();
        var onFailure = await s.AddAwaitingAsync(parent, ContinuationCondition.OnFailure);
        var below = await s.AddAwaitingAsync(onFailure, ContinuationCondition.OnSuccess);
        var further = await s.AddAwaitingAsync(below, ContinuationCondition.OnCompletion);
        var onSuccess = await s.AddAwaitingAsync(parent, ContinuationCondition.OnSuccess);

        var resolved = (await s.Store.EndRunAsync(parent, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        var listed = resolved!.Jobs.Select(j => j.Id).ToList();
        listed.Should().BeEquivalentTo([onFailure, below, further, onSuccess]);
        listed.IndexOf(below).Should().BeGreaterThan(listed.IndexOf(onFailure));
        listed.IndexOf(further).Should().BeGreaterThan(listed.IndexOf(below));
        (await LastAsync(s, onFailure)).Should().Be((JobState.Cancelled, JobTransitionReason.ConditionNotMet, "runner"));
        (await LastAsync(s, below)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled, "runner"));
        (await LastAsync(s, further)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled, "runner"));
        (await LastAsync(s, onSuccess)).Should().Be((JobState.Enqueued, JobTransitionReason.ParentSucceeded, "runner"));
    }

    public static async Task AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesItAsync(
        ContinuationStore s)
    {
        var (parent, claim) = await s.ProcessingAsync();
        var child = await s.AddAwaitingAsync(parent, ContinuationCondition.OnSuccess);
        var below = await s.AddAwaitingAsync(child, ContinuationCondition.OnCompletion);

        var cancellation = await s.Store.CancelJobAsync(child, "operator", Ct);

        (cancellation!.PreviousState, cancellation.Changed, cancellation.Job.State).Should().Be((JobState.Awaiting, true, JobState.Cancelled));
        cancellation.Continuations.Jobs.Select(j => j.Id).Should().Equal(below);
        (await LastAsync(s, child)).Should().Be((JobState.Cancelled, JobTransitionReason.Cancelled, "operator"), "an operator's cancel is no ConditionNotMet");
        (await LastAsync(s, below)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled, "operator"));

        var resolved = (await s.Store.EndRunAsync(parent, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        resolved!.Jobs.Should().BeEmpty("a continuation that no longer awaits is never moved by its parent");
        (await s.JobAsync(child)).State.Should().Be(JobState.Cancelled);
        (await s.HistoryAsync(child)).Should().HaveCount(2);
    }

    public static async Task AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBeforeAsync(ContinuationStore s)
    {
        var (running, claim) = await s.ProcessingAsync();

        var steps = await s.Store.CreateChainAsync(
            [ContinuationStore.Child(parentId: running), ContinuationStore.Child(), ContinuationStore.Child()], ContinuationStore.Client, Ct);

        steps.Select(c => (c.Outcome, c.State)).Should().Equal(
            (JobCreationOutcome.Created, JobState.Enqueued), (JobCreationOutcome.Created, JobState.Awaiting), (JobCreationOutcome.Created, JobState.Awaiting));
        steps.Select(c => c.JobId).Should().OnlyHaveUniqueItems();
        var (a, b, c) = (await s.JobAsync(steps[0].JobId), await s.JobAsync(steps[1].JobId), await s.JobAsync(steps[2].JobId));
        (a.State, a.ParentId, a.ContinuationCondition).Should().Be((JobState.Enqueued, (JobId?)running, (ContinuationCondition?)null), "the first step is no continuation");
        (b.State, b.ParentId, b.ContinuationCondition).Should().Be((JobState.Awaiting, (JobId?)a.Id, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        (c.State, c.ParentId, c.ContinuationCondition).Should().Be((JobState.Awaiting, (JobId?)b.Id, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        Shape(await s.HistoryAsync(a.Id)).Should().Equal((null, JobState.Enqueued, JobTransitionReason.Created, ContinuationStore.Client));
        foreach (var later in new[] { b.Id, c.Id })
        {
            Shape(await s.HistoryAsync(later)).Should().Equal((null, JobState.Awaiting, JobTransitionReason.Created, ContinuationStore.Client));
        }

        (await s.Store.EndRunAsync(running, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations.Jobs
            .Should().BeEmpty("the job whose execution created the chain is the first step's parent, not a job it continues");
        (await s.JobAsync(a.Id)).State.Should().Be(JobState.Enqueued);
        (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct))!.Job.Id.Should().Be(a.Id);
        (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct)).Should().BeNull("the later steps await");

        var one = await s.Store.CreateChainAsync([ContinuationStore.Child()], ContinuationStore.Client, Ct);
        one.Select(x => (x.Outcome, x.State)).Should().Equal((JobCreationOutcome.Created, JobState.Enqueued));
        (await s.JobAsync(one[0].JobId)).ContinuationCondition.Should().BeNull();
    }

    public static async Task AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOnAsync(ContinuationStore s)
    {
        var steps = await s.Store.CreateChainAsync(
            [ContinuationStore.Child(maxAttempts: 1), ContinuationStore.Child(), ContinuationStore.Child()], ContinuationStore.Client, Ct);
        var (import, report, archive) = (steps[0].JobId, steps[1].JobId, steps[2].JobId);
        var first = await s.ClaimAsync(import);

        var deadLettered = (await s.Store.EndRunAsync(import, first.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted), Ct))?.Continuations;

        deadLettered!.Jobs.Should().BeEmpty();
        (await s.JobAsync(report)).State.Should().Be(JobState.Awaiting, "a dead-lettered step leaves the rest of the chain awaiting");
        (await s.JobAsync(archive)).State.Should().Be(JobState.Awaiting);

        (await s.Store.RequeueJobAsync(import, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var second = await s.ClaimAsync(import);
        var succeeded = (await s.Store.EndRunAsync(import, second.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        succeeded!.Jobs.Select(j => (j.Id, j.State)).Should().Equal((report, JobState.Enqueued));
        (await s.JobAsync(archive)).State.Should().Be(JobState.Awaiting, "only the next step is released");

        var third = await s.ClaimAsync(report);
        (await s.Store.EndRunAsync(report, third.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations.Jobs
            .Select(j => (j.Id, j.State)).Should().Equal((archive, JobState.Enqueued));
    }

    public static async Task ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync(ContinuationStore s)
    {
        var parent = await s.CreateAsync(JobState.Enqueued);
        var before = await s.AllIdsAsync();
        var store = s.Store;
        var later = ConformanceTime.Start.AddDays(1);
        static NewJob Timed(JobId? parentId, TimeSpan? delay = null, DateTimeOffset? at = null) =>
            new(ContinuationStore.Name, ContinuationStore.Payload, ContinuationStore.ChildQueue, scheduledAt: at, delay: delay, parentId: parentId);

        await Refused<ArgumentException>(() => store.CreateContinuationAsync(ContinuationStore.Child(), ContinuationCondition.OnSuccess, "client", Ct), "no parent id");
        await Refused<ArgumentException>(() => store.CreateContinuationAsync(Timed(parent, delay: TimeSpan.FromHours(1)), ContinuationCondition.OnSuccess, "client", Ct), "a delay");
        await Refused<ArgumentException>(() => store.CreateContinuationAsync(Timed(parent, at: later), ContinuationCondition.OnSuccess, "client", Ct), "a time");
        await Refused<ArgumentOutOfRangeException>(() => store.CreateContinuationAsync(ContinuationStore.Child(parent), (ContinuationCondition)3, "client", Ct), "a batch-level or unknown condition");
        await Refused<ArgumentOutOfRangeException>(() => store.CreateContinuationAsync(ContinuationStore.Child(parent), (ContinuationCondition)(-1), "client", Ct), "an undefined condition");
        await Refused<ArgumentNullException>(() => store.CreateContinuationAsync(null!, ContinuationCondition.OnSuccess, "client", Ct), "no job");
        await Refused<ArgumentException>(() => store.CreateChainAsync([], "client", Ct), "an empty chain");
        await Refused<ArgumentNullException>(() => store.CreateChainAsync(null!, "client", Ct), "no chain");
        await Refused<ArgumentNullException>(() => store.CreateChainAsync([ContinuationStore.Child(), null!], "client", Ct), "a null step");
        await Refused<ArgumentException>(() => store.CreateChainAsync([ContinuationStore.Child(), Timed(null, delay: TimeSpan.FromHours(1))], "client", Ct), "a step with a delay");
        await Refused<ArgumentException>(() => store.CreateChainAsync([Timed(null, at: later), ContinuationStore.Child()], "client", Ct), "a first step with a time");
        await Refused<ArgumentException>(() => store.CreateChainAsync([ContinuationStore.Child(), ContinuationStore.Child(parent)], "client", Ct), "a later step with a parent id");

        (await s.AllIdsAsync()).Should().BeEquivalentTo(before, "a refused call stores nothing");

        static async Task Refused<TException>(Func<Task> call, string because)
            where TException : Exception =>
            await call.Should().ThrowAsync<TException>(because);
    }

    public static async Task AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStoredAsync(ContinuationStore s, MissingParent how)
    {
        await s.CreateAsync(JobState.Enqueued);
        JobId[] missing;
        switch (how)
        {
            case MissingParent.NeverExisted:
                missing = [new JobId("9000000000000000000"), new JobId("no-such-job")];
                break;
            case MissingParent.Deleted:
                var deleted = await s.CreateAsync(JobState.DeadLettered);
                (await s.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
                missing = [deleted];
                break;
            default:
                var removed = await s.CreateAsync(JobState.Succeeded);
                await s.AgeAsync(removed, TimeSpan.FromDays(2));
                var day = TimeSpan.FromDays(1);
                (await s.Store.RemoveExpiredJobsAsync(day, day, day, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).Should().Contain(removed);
                missing = [removed];
                break;
        }

        var before = await s.AllIdsAsync();

        foreach (var parent in missing)
        {
            foreach (var condition in Conditions)
            {
                (await s.AddAsync(parent, condition)).Should().BeNull("no job {0} is stored to continue", parent);
            }

            (await s.AddAsync(parent, ContinuationCondition.OnSuccess, uniqueKey: "free-key")).Should().BeNull();
        }

        (await s.AllIdsAsync()).Should().BeEquivalentTo(before, "a refused call stores nothing");
        (await s.Store.CreateJobAsync(ContinuationStore.Child(uniqueKey: "free-key"), "client", Ct)).Outcome
            .Should().Be(JobCreationOutcome.Created, "a refused continuation took no key");
    }

    public static async Task AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndNamesTheHolderAsync(ContinuationStore s, DuplicatePolicy policy)
    {
        var holder = (await s.Store.CreateJobAsync(ContinuationStore.Parent(uniqueKey: "k"), "client", Ct)).JobId;
        var parent = await s.CreateAsync(JobState.Enqueued);
        var before = await s.AllIdsAsync();

        var add = () => s.AddAsync(parent, ContinuationCondition.OnSuccess, uniqueKey: "k", policy: policy);

        if (policy == DuplicatePolicy.Error)
        {
            (await add.Should().ThrowAsync<DuplicateJobException>()).Which.ExistingJobId.Should().Be(holder);
        }
        else
        {
            var creation = (await add())!;
            (creation.JobId, creation.Outcome, creation.State).Should().Be((holder, JobCreationOutcome.Duplicate, (JobState?)null));
        }

        (await s.AllIdsAsync()).Should().BeEquivalentTo(before);
    }

    public static async Task AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNoneAsync(ContinuationStore s)
    {
        var parent = await s.CreateAsync(JobState.Enqueued);
        var awaiting = (await s.AddAsync(parent, ContinuationCondition.OnSuccess, uniqueKey: "awaiting-key"))!;
        awaiting.State.Should().Be(JobState.Awaiting);
        var cancelledParent = await s.CreateAsync(JobState.Cancelled);
        var succeededParent = await s.CreateAsync(JobState.Succeeded);

        var withCancelledParent = (await s.AddAsync(cancelledParent, ContinuationCondition.OnSuccess, uniqueKey: "cancelled-key"))!;
        var conditionNotMet = (await s.AddAsync(succeededParent, ContinuationCondition.OnFailure, uniqueKey: "not-met-key"))!;

        (withCancelledParent.Outcome, withCancelledParent.State).Should().Be((JobCreationOutcome.Created, (JobState?)JobState.Cancelled));
        (conditionNotMet.Outcome, conditionNotMet.State).Should().Be((JobCreationOutcome.Created, (JobState?)JobState.Cancelled));
        var again = await s.Store.CreateJobAsync(ContinuationStore.Child(uniqueKey: "awaiting-key"), "client", Ct);
        (again.JobId, again.Outcome).Should().Be((awaiting.JobId, JobCreationOutcome.Duplicate), "an awaiting job is active and holds its key");
        foreach (var key in new[] { "cancelled-key", "not-met-key" })
        {
            (await s.Store.CreateJobAsync(ContinuationStore.Child(uniqueKey: key), "client", Ct)).Outcome
                .Should().Be(JobCreationOutcome.Created, "a continuation stored cancelled holds no key");
        }
    }

    public static async Task AChainStepWhoseKeyIsHeld_UnderError_FailsTheCall_NamingTheHolder_AndStoresNoStepAsync(ContinuationStore s)
    {
        var holder = (await s.Store.CreateJobAsync(ContinuationStore.Parent(uniqueKey: "k"), "client", Ct)).JobId;
        var before = await s.AllIdsAsync();

        var refused = await FluentActions.Awaiting(() => s.Store.CreateChainAsync(
                [ContinuationStore.Child(), ContinuationStore.Child(uniqueKey: "k", policy: DuplicatePolicy.Error), ContinuationStore.Child()], ContinuationStore.Client, Ct))
            .Should().ThrowAsync<DuplicateJobException>();
        var refusedWithinTheChain = await FluentActions.Awaiting(() => s.Store.CreateChainAsync(
                [ContinuationStore.Child(uniqueKey: "chain-key"), ContinuationStore.Child(uniqueKey: "chain-key", policy: DuplicatePolicy.Error)], ContinuationStore.Client, Ct))
            .Should().ThrowAsync<DuplicateJobException>("an earlier step of the chain holds the key");

        (refused.Which.ExistingJobId, refused.Which.UniqueKey).Should().Be((holder, "k"), "the exception names the job that holds the key");
        refusedWithinTheChain.Which.UniqueKey.Should().Be("chain-key");
        (await s.AllIdsAsync()).Should().BeEquivalentTo(before, "no step of a refused chain is stored");
        (await s.Store.CreateJobAsync(ContinuationStore.Child(uniqueKey: "chain-key"), "client", Ct)).Outcome
            .Should().Be(JobCreationOutcome.Created, "the refused chain holds no key");
    }

    public static async Task AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolderAsync(
        ContinuationStore s, DuplicatePolicy policy)
    {
        var (holder, claim) = await s.ProcessingAsync(uniqueKey: "k");

        var steps = await s.Store.CreateChainAsync(
            [ContinuationStore.Child(), ContinuationStore.Child(uniqueKey: "k", policy: policy), ContinuationStore.Child()], ContinuationStore.Client, Ct);

        steps.Select(c => (c.Outcome, c.State)).Should().Equal(
            (JobCreationOutcome.Created, JobState.Enqueued), (JobCreationOutcome.Duplicate, null), (JobCreationOutcome.Created, JobState.Awaiting));
        steps[1].JobId.Should().Be(holder);
        var last = await s.JobAsync(steps[2].JobId);
        (last.ParentId, last.ContinuationCondition).Should().Be(((JobId?)holder, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        (await s.Store.EndRunAsync(holder, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations.Jobs
            .Select(j => (j.Id, j.State)).Should().Equal((last.Id, JobState.Enqueued));

        var withinTheChain = await s.Store.CreateChainAsync(
            [ContinuationStore.Child(uniqueKey: "y"), ContinuationStore.Child(), ContinuationStore.Child(uniqueKey: "y", policy: policy), ContinuationStore.Child()], ContinuationStore.Client, Ct);

        withinTheChain.Select(c => c.Outcome).Should().Equal(
            JobCreationOutcome.Created, JobCreationOutcome.Created, JobCreationOutcome.Duplicate, JobCreationOutcome.Created);
        withinTheChain[2].JobId.Should().Be(withinTheChain[0].JobId, "the first step holds the key");
        (await s.JobAsync(withinTheChain[3].JobId)).ParentId.Should().Be(withinTheChain[0].JobId, "the step after the duplicate continues its holder");
    }

    public static async Task ARequeuedParent_ReleasesNoContinuationASecondTimeAsync(ContinuationStore s, bool deadLettered)
    {
        var (parent, claim) = await s.ProcessingAsync(maxAttempts: deadLettered ? 1 : 5);
        var condition = deadLettered ? ContinuationCondition.OnFailure : ContinuationCondition.OnSuccess;
        var child = await s.AddAwaitingAsync(parent, condition);
        (await FinishAsync(s, parent, claim, deadLettered))!.Jobs.Select(j => j.Id).Should().Equal(child);

        (await s.Store.RequeueJobAsync(parent, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var again = await s.ClaimAsync(parent);
        var second = await FinishAsync(s, parent, again, deadLettered);

        second!.Jobs.Should().BeEmpty("the continuation no longer awaits");
        var history = await s.HistoryAsync(child);
        history.Should().HaveCount(2);
        history.Count(t => t.To == JobState.Enqueued).Should().Be(1, "it is released once");

        static async Task<ResolvedContinuations?> FinishAsync(ContinuationStore s, JobId parent, ClaimedJob claim, bool deadLettered)
        {
            var outcome = deadLettered
                ? RunOutcome.Failed(ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted)
                : RunOutcome.Succeeded();
            return (await s.Store.EndRunAsync(parent, claim.LeaseToken, "runner", outcome, Ct))?.Continuations;
        }
    }

    public static async Task ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOneAsync(ContinuationStore s)
    {
        var cancelledParent = await s.CreateAsync(JobState.Enqueued);
        var cancelled = await s.AddAwaitingAsync(cancelledParent, ContinuationCondition.OnCompletion);
        (await s.Store.CancelJobAsync(cancelledParent, "operator", Ct))!.Continuations.Jobs.Select(j => j.Id).Should().Equal(cancelled);

        (await s.Store.RequeueJobAsync(cancelledParent, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var claim = await s.ClaimAsync(cancelledParent);
        (await s.Store.EndRunAsync(cancelledParent, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations.Jobs.Should().BeEmpty();

        (await s.JobAsync(cancelled)).State.Should().Be(JobState.Cancelled, "a continuation cancelled with its parent is not brought back");
        (await s.HistoryAsync(cancelled)).Should().HaveCount(2);

        var (released, first) = await s.ProcessingAsync();
        var enqueued = await s.AddAwaitingAsync(released, ContinuationCondition.OnSuccess);
        await s.Store.EndRunAsync(released, first.LeaseToken, "runner", RunOutcome.Succeeded(), Ct);
        (await s.Store.RequeueJobAsync(released, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

        var cancellation = await s.Store.CancelJobAsync(released, "operator", Ct);

        cancellation!.Continuations.Jobs.Should().BeEmpty("the continuation it released no longer awaits");
        (await s.JobAsync(enqueued)).State.Should().Be(JobState.Enqueued);
        (await s.HistoryAsync(enqueued)).Should().HaveCount(2);
    }

    public static async Task DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthersAsync(ContinuationStore s)
    {
        var deadLettered = await s.CreateAsync(JobState.DeadLettered);
        var awaiting = await s.AddAwaitingAsync(deadLettered, ContinuationCondition.OnSuccess);
        var succeeded = await s.CreateAsync(JobState.Succeeded);
        var enqueued = (await s.AddAsync(succeeded, ContinuationCondition.OnCompletion))!.JobId;

        (await s.Store.DeleteJobAsync(deadLettered, "operator", Ct)).Should().NotBeNull();
        var orphan = await s.JobAsync(awaiting);
        (orphan.State, orphan.ParentId).Should().Be((JobState.Cancelled, (JobId?)deadLettered), "nothing is left to release it");
        (await s.HistoryAsync(awaiting))[^1].Reason.Should().Be(JobTransitionReason.ParentRemoved);

        await s.AgeAsync(succeeded, TimeSpan.FromDays(2));
        var day = TimeSpan.FromDays(1);
        (await s.Store.RemoveExpiredJobsAsync(day, day, day, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).Should().Contain(succeeded);

        (await s.JobAsync(enqueued)).State.Should().Be(JobState.Enqueued);
        (await s.HistoryAsync(enqueued)).Should().ContainSingle();
    }

    public static async Task ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcomeAsync(ContinuationStore s)
    {
        var (parent, claim) = await s.ProcessingAsync();
        var deleted = await s.AddAwaitingAsync(parent, ContinuationCondition.OnSuccess);
        var kept = await s.AddAwaitingAsync(parent, ContinuationCondition.OnSuccess);
        (await s.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();

        var resolved = (await s.Store.EndRunAsync(parent, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        resolved!.Jobs.Select(j => j.Id).Should().Equal(kept);
        (await s.Store.GetJobAsync(deleted, Ct)).Should().BeNull();
    }

    /// <summary>What the parent's outcome does to an awaiting continuation with the condition; null while it keeps awaiting.</summary>
    public static (JobState State, JobTransitionReason Reason)? Expected(JobState parentState, ContinuationCondition condition) =>
        (parentState, condition) switch
        {
            (JobState.Succeeded, ContinuationCondition.OnSuccess or ContinuationCondition.OnCompletion) => (JobState.Enqueued, JobTransitionReason.ParentSucceeded),
            (JobState.Succeeded, ContinuationCondition.OnFailure) => (JobState.Cancelled, JobTransitionReason.ConditionNotMet),
            (JobState.DeadLettered, ContinuationCondition.OnFailure or ContinuationCondition.OnCompletion) => (JobState.Enqueued, JobTransitionReason.ParentDeadLettered),
            (JobState.Cancelled, _) => (JobState.Cancelled, JobTransitionReason.ParentCancelled),
            _ => null,
        };

    private static JobState FinishedState(Outcome outcome) => outcome switch
    {
        Outcome.Succeeded => JobState.Succeeded,
        Outcome.AttemptsExhausted or Outcome.RetryDeclined or Outcome.PermanentFailure or Outcome.Timeout or Outcome.RecoveredAtLastAttempt
            => JobState.DeadLettered,
        _ => JobState.Cancelled,
    };

    /// <summary>
    /// Puts a parent where the outcome starts from, and gives the call that finishes it, which answers the continuations
    /// it resolved, and the node that call records.
    /// </summary>
    private static async Task<(JobId Parent, Func<Task<IReadOnlyList<JobInfo>>> Finish, string Node)> PrepareAsync(ContinuationStore s, Outcome outcome)
    {
        switch (outcome)
        {
            case Outcome.Succeeded:
            {
                var (id, claim) = await s.ProcessingAsync();
                return (id, async () => (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations.Jobs, "runner");
            }

            case Outcome.AttemptsExhausted or Outcome.RetryDeclined or Outcome.PermanentFailure or Outcome.Timeout:
            {
                var (id, claim) = await s.ProcessingAsync(maxAttempts: outcome == Outcome.AttemptsExhausted ? 1 : 5);
                var reason = outcome switch
                {
                    Outcome.AttemptsExhausted => JobTransitionReason.AttemptsExhausted,
                    Outcome.RetryDeclined => JobTransitionReason.RetryDeclined,
                    Outcome.PermanentFailure => JobTransitionReason.PermanentFailure,
                    _ => JobTransitionReason.Timeout,
                };
                return (id, async () =>
                {
                    var marked = (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, reason), Ct))?.Continuations;
                    (await s.HistoryAsync(id))[^1].Reason.Should().Be(reason);
                    return marked!.Jobs;
                }, "runner");
            }

            case Outcome.RecoveredAtLastAttempt or Outcome.CancelledByRecovery:
            {
                var (id, _) = await s.ProcessingAsync(maxAttempts: outcome == Outcome.RecoveredAtLastAttempt ? 1 : 5);
                if (outcome == Outcome.CancelledByRecovery)
                {
                    (await s.Store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();
                }

                return (id, async () =>
                {
                    await s.ExpireLeaseAsync(id);
                    var recovery = await s.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct);
                    recovery.Select(j => (j.Id, j.State)).Should().Equal((id, FinishedState(outcome)));
                    return recovery.Continuations.Jobs;
                }, "sweeper");
            }

            case Outcome.CancelledWhileProcessing:
            {
                var (id, claim) = await s.ProcessingAsync();
                (await s.Store.CancelJobAsync(id, "operator", Ct))!.Continuations.Jobs.Should().BeEmpty("a request moves nothing");
                return (id, async () => (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Cancelled(), Ct))!.Continuations.Jobs, "runner");
            }

            default:
            {
                var state = outcome switch
                {
                    Outcome.CancelledScheduled => JobState.Scheduled,
                    Outcome.CancelledEnqueued => JobState.Enqueued,
                    Outcome.CancelledAwaiting => JobState.Awaiting,
                    Outcome.CancelledFailed => JobState.Failed,
                    _ => JobState.Unroutable,
                };
                var id = await s.CreateAsync(state);
                return (id, async () =>
                {
                    var cancellation = await s.Store.CancelJobAsync(id, "operator", Ct);
                    (cancellation!.PreviousState, cancellation.Changed).Should().Be((state, true));
                    return cancellation.Continuations.Jobs;
                }, "operator");
            }
        }
    }

    private static async Task<(JobState State, JobTransitionReason Reason, string Node)> LastAsync(ContinuationStore s, JobId id)
    {
        var last = (await s.HistoryAsync(id))[^1];
        return (last.To, last.Reason, last.Node);
    }

    private static (JobState? From, JobState To, JobTransitionReason Reason, string Node)[] Shape(IReadOnlyList<JobTransition> history) =>
        [.. history.Select(t => (t.From, t.To, t.Reason, t.Node))];
}
