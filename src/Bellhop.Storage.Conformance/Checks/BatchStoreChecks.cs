using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Batches checked the same way on every store: each store's tests call these with its own
/// <see cref="ContinuationStore"/>, empty and with its schema in place. The expected outcomes are written out here
/// rather than taken from <c>BatchRules</c>, so a rule that drifts from the contract fails on both stores.
/// </summary>
/// <remarks>
/// Members are created in <see cref="MemberQueue"/> and batch continuations in <see cref="ContinuationStore.ChildQueue"/>,
/// so a claim of the child queue takes only released continuations. A check that makes a member unroutable keeps it the
/// only enqueued job, as <see cref="ContinuationStore.MakeUnroutableAsync"/> requires.
/// </remarks>
internal static class BatchStoreChecks
{
    /// <summary>The queue every member is created in.</summary>
    public const string MemberQueue = "members";

    public const string BatchName = "nightly-export";

    /// <summary>The node every retention call is made as.</summary>
    public const string Cleaner = "cleaner";

    public const string Tag = "team:billing";

    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public static readonly TimeSpan Month = TimeSpan.FromDays(30);

    /// <summary>How a member leaves the unfinished states, by each store member that can do it.</summary>
    public enum MemberEnd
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

        /// <summary>CancelJobAsync of an enqueued member.</summary>
        CancelledEnqueued = 6,

        /// <summary>CancelJobAsync of a member that failed and waits for its retry.</summary>
        CancelledFailed = 7,

        /// <summary>CancelJobAsync of an unroutable member.</summary>
        CancelledUnroutable = 8,

        /// <summary>A cancellation request, then EndRunAsync by the node running the member.</summary>
        CancelledWhileProcessing = 9,

        /// <summary>A cancellation request, then RecoverExpiredLeasesAsync once the run is lost.</summary>
        CancelledByRecovery = 10,

        /// <summary>DeleteJobAsync of an enqueued member.</summary>
        DeletedEnqueued = 11,

        /// <summary>DeleteJobAsync of a member that failed and waits for its retry.</summary>
        DeletedFailed = 12,

        /// <summary>DeleteJobAsync of an unroutable member.</summary>
        DeletedUnroutable = 13,

        /// <summary>DeleteJobAsync of a member that has succeeded.</summary>
        DeletedSucceeded = 14,

        /// <summary>DeleteJobAsync of a dead-lettered member.</summary>
        DeletedDeadLettered = 15,

        /// <summary>DeleteJobAsync of a cancelled member.</summary>
        DeletedCancelled = 16,
    }

    /// <summary>The ends that take a member from an unfinished state, so the last one moves its batch.</summary>
    public static readonly ImmutableArray<MemberEnd> LastEnds =
        [.. Enum.GetValues<MemberEnd>().Where(end => end is not (MemberEnd.DeletedSucceeded or MemberEnd.DeletedDeadLettered or MemberEnd.DeletedCancelled))];

    /// <summary>The unfinished states a member can be put in through the store's own operations.</summary>
    public static readonly ImmutableArray<JobState> UnfinishedMemberStates = [JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParentAsync(ContinuationStore s)
    {
        var running = await s.CreateAsync(JobState.Processing);

        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(
                BatchName,
                [Member(parentId: running), Member(key: "member-key")],
                [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded),
                    new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);

        creation.BatchId.Should().NotBeNull();
        creation.State.Should().Be(BatchState.Open);
        creation.Members.Select(c => (c.Outcome, c.State)).Should().Equal(
            (JobCreationOutcome.Created, JobState.Enqueued), (JobCreationOutcome.Created, JobState.Enqueued));
        creation.Continuations.Select(c => (c.Outcome, c.State)).Should().Equal(
            (JobCreationOutcome.Created, JobState.Awaiting), (JobCreationOutcome.Created, JobState.Awaiting));
        var id = creation.BatchId!;
        var batch = await BatchAsync(s, id);
        (batch.Id, batch.Name, batch.State, batch.MemberCount).Should().Be((id, BatchName, BatchState.Open, 2));

        JobId?[] parents = [running, null];
        for (var i = 0; i < 2; i++)
        {
            var member = await s.JobAsync(creation.Members[i].JobId);
            (member.State, member.BatchId, member.ContinuationCondition, member.ParentId, member.Queue)
                .Should().Be((JobState.Enqueued, id, (ContinuationCondition?)null, parents[i], MemberQueue), "member {0} carries the batch's id", i);
            var created = (await s.HistoryAsync(member.Id)).Should().ContainSingle().Which;
            (created.From, created.To, created.Reason, created.Node, created.At)
                .Should().Be(((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, ContinuationStore.Client, batch.CreatedAt));
        }

        ContinuationCondition[] conditions = [ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted];
        for (var i = 0; i < 2; i++)
        {
            var continuation = await s.JobAsync(creation.Continuations[i].JobId);
            (continuation.State, continuation.BatchId, continuation.ContinuationCondition, continuation.ParentId, continuation.Queue)
                .Should().Be((JobState.Awaiting, id, (ContinuationCondition?)conditions[i], (JobId?)null, ContinuationStore.ChildQueue),
                    "a batch continuation continues its batch, not a job");
            var created = (await s.HistoryAsync(continuation.Id)).Should().ContainSingle().Which;
            (created.From, created.To, created.Reason, created.Node, created.At)
                .Should().Be(((JobState?)null, JobState.Awaiting, JobTransitionReason.Created, ContinuationStore.Client, batch.CreatedAt));
            (await s.Store.ClaimJobByIdAsync(continuation.Id, "node-b", ContinuationStore.Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "an awaiting job is never claimed");
        }

        (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct)).Should().BeNull();
        (await s.Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-b", Ct)).Promoted.Should().BeEmpty();
        var claimed = await s.Store.ClaimJobAsync(MemberClaim(), Ct);
        creation.Members.Select(c => c.JobId).Should().Contain(claimed!.Job.Id, "a member is enqueued, so a worker can claim it at once");

        var again = await CreateAsync(s, [Member()]);
        again.Id.Should().NotBe(id, "each batch has an id of its own");
        (await BatchAsync(s, again.Id)).Name.Should().Be(BatchName, "a name is a label, which other batches may share");
        (await BatchAsync(s, id)).State.Should().Be(BatchState.Open);
    }

    public static async Task BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync(ContinuationStore s)
    {
        var parent = await s.CreateAsync(JobState.Enqueued);
        var before = await s.AllIdsAsync();
        NewBatchContinuation Continuation(NewJob? job = null, ContinuationCondition condition = ContinuationCondition.OnBatchSucceeded) =>
            new(job ?? ContinuationStore.Child(), condition);
        NewBatch Batch(IReadOnlyList<NewJob>? members = null, params NewBatchContinuation[] continuations) =>
            new(BatchName, members ?? [Member()], continuations);

        var refused = new List<(string What, Func<Task> Call, Type Exception)>
        {
            ("no member", () => s.Store.CreateBatchAsync(Batch([]), ContinuationStore.Client, Ct), typeof(ArgumentException)),
            ("a member with a delay", () => s.Store.CreateBatchAsync(
                Batch([Member(), Timed(delay: TimeSpan.FromHours(1))]), ContinuationStore.Client, Ct), typeof(ArgumentException)),
            ("a member with a time", () => s.Store.CreateBatchAsync(
                Batch([Timed(at: DateTimeOffset.UnixEpoch.AddYears(80))]), ContinuationStore.Client, Ct), typeof(ArgumentException)),
            ("a continuation with a delay", () => s.Store.CreateBatchAsync(
                Batch(null, Continuation(new NewJob(ContinuationStore.Name, ContinuationStore.Payload, ContinuationStore.ChildQueue, delay: TimeSpan.FromHours(1)))),
                ContinuationStore.Client, Ct), typeof(ArgumentException)),
            ("a continuation with a parent", () => s.Store.CreateBatchAsync(
                Batch(null, Continuation(ContinuationStore.Child(parent))), ContinuationStore.Client, Ct), typeof(ArgumentException)),
            ("an undefined condition", () => s.Store.CreateBatchAsync(
                Batch(null, Continuation(condition: (ContinuationCondition)99)), ContinuationStore.Client, Ct), typeof(ArgumentOutOfRangeException)),
            ("no batch", () => s.Store.CreateBatchAsync(null!, ContinuationStore.Client, Ct), typeof(ArgumentNullException)),
            ("no node", () => s.Store.CreateBatchAsync(Batch(), null!, Ct), typeof(ArgumentNullException)),
            ("a node id that is not valid", () => s.Store.CreateBatchAsync(Batch(), " node ", Ct), typeof(ArgumentException)),
        };
        foreach (var condition in new[] { ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion })
        {
            refused.Add(($"the job condition {condition}", () => s.Store.CreateBatchAsync(
                Batch(null, Continuation(), Continuation(condition: condition)), ContinuationStore.Client, Ct), typeof(ArgumentOutOfRangeException)));
        }

        foreach (var (what, call, exception) in refused)
        {
            var thrown = await call.Should().ThrowAsync<ArgumentException>($"a batch with {what} is refused");
            thrown.Which.Should().BeOfType(exception, "a batch with {0} is refused with {1}", what, exception.Name);
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => s.Store.CreateBatchAsync(Batch(), ContinuationStore.Client, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        (await s.AllIdsAsync()).Should().Equal(before, "a refused batch stores no job");
        await FluentActions.Awaiting(() => s.Store.GetBatchAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
    }

    public static async Task AnEntryWhoseKeyIsHeld_UnderError_StoresNothingOfTheBatch_AndTheAnswerEndsAtThatEntryAsync(ContinuationStore s, string heldBy)
    {
        var holder = heldBy == "an earlier member" ? null : (JobId?)await s.CreateAsync(JobState.Enqueued, uniqueKey: "k");
        var before = await s.AllIdsAsync();
        var refusedMember = heldBy is "an active job" or "an earlier member";
        IReadOnlyList<NewJob> members = heldBy switch
        {
            "an earlier member" => [Member(), Member(key: "k"), Member(key: "k", policy: DuplicatePolicy.Error), Member()],
            "an active job" => [Member(), Member(key: "k", policy: DuplicatePolicy.Error), Member()],
            _ => [Member(), Member()],
        };
        NewBatchContinuation[] continuations = heldBy == "an active job, from a continuation"
            ? [new(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded),
                new(ContinuationStore.Child(uniqueKey: "k", policy: DuplicatePolicy.Error), ContinuationCondition.OnBatchCompleted),
                new(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded)]
            : [new(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded)];

        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, members, continuations), ContinuationStore.Client, Ct);

        (creation.BatchId, creation.State).Should().Be(((string?)null, (BatchState?)null), "nothing was stored");
        var refused = refusedMember ? creation.Members[^1] : creation.Continuations[^1];
        refused.Outcome.Should().Be(JobCreationOutcome.Duplicate);
        refused.JobId.Should().Be(holder ?? creation.Members[1].JobId, "the answer names the job that holds the key");
        if (refusedMember)
        {
            creation.Members.Should().HaveCount(heldBy == "an earlier member" ? 3 : 2, "the answer ends at the refused member");
            creation.Continuations.Should().BeEmpty();
        }
        else
        {
            creation.Members.Should().HaveCount(2);
            creation.Continuations.Should().HaveCount(2, "the answer ends at the refused continuation");
        }

        creation.Members.Concat(creation.Continuations).Where(c => c != refused)
            .Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        (await s.AllIdsAsync()).Should().Equal(before, "neither the batch nor any of its jobs is stored");
        if (holder is { } held)
        {
            (await s.JobAsync(held)).Should().Match<JobInfo>(j => j.State == JobState.Enqueued && j.BatchId == null);
        }
    }

    public static async Task AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthersAsync(
        ContinuationStore s, DuplicatePolicy policy)
    {
        var holder = await s.CreateAsync(JobState.Enqueued, uniqueKey: "k");
        var otherHolder = await s.CreateAsync(JobState.Processing, uniqueKey: "k2");

        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(
                BatchName,
                [Member(), Member(key: "k", policy: policy)],
                [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded),
                    new NewBatchContinuation(ContinuationStore.Child(uniqueKey: "k2", policy: policy), ContinuationCondition.OnBatchSucceeded)]),
            ContinuationStore.Client,
            Ct);

        creation.State.Should().Be(BatchState.Open);
        creation.Members.Select(c => (c.Outcome, c.State)).Should().Equal(
            (JobCreationOutcome.Created, JobState.Enqueued), (JobCreationOutcome.Duplicate, (JobState?)null));
        creation.Members[1].JobId.Should().Be(holder);
        creation.Continuations.Select(c => c.Outcome).Should().Equal(JobCreationOutcome.Created, JobCreationOutcome.Duplicate);
        creation.Continuations[1].JobId.Should().Be(otherHolder);
        (await BatchAsync(s, creation.BatchId!)).MemberCount.Should().Be(1, "only the member it created counts");
        (await s.JobAsync(holder)).BatchId.Should().BeNull("the holder does not become a member");
        (await s.JobAsync(otherHolder)).BatchId.Should().BeNull();

        var resolved = await SucceedAsync(s, creation.Members[0].JobId);

        var batch = await BatchAsync(s, creation.BatchId!);
        batch.State.Should().Be(BatchState.Succeeded, "every member it was created with has succeeded, while the holder still waits");
        resolved.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(batch);
        resolved.Jobs.Select(j => (j.Id, j.State)).Should().Equal((creation.Continuations[0].JobId, JobState.Enqueued));
        (await s.JobAsync(holder)).State.Should().Be(JobState.Enqueued);
    }

    public static async Task ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnceAsync(ContinuationStore s)
    {
        var holder = await s.CreateAsync(JobState.Enqueued, uniqueKey: "k");

        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(
                BatchName,
                [Member(key: "k"), Member(key: "k", policy: DuplicatePolicy.ReplaceSchedule)],
                [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded),
                    new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);

        creation.State.Should().Be(BatchState.Succeeded, "every member it was created with, none, has succeeded");
        creation.Members.Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Duplicate && c.JobId == holder);
        creation.Continuations.Select(c => (c.Outcome, c.State)).Should().Equal(
            (JobCreationOutcome.Created, JobState.Enqueued), (JobCreationOutcome.Created, JobState.Enqueued));
        var batch = await BatchAsync(s, creation.BatchId!);
        (batch.State, batch.MemberCount).Should().Be((BatchState.Succeeded, 0));
        foreach (var continuation in creation.Continuations)
        {
            var job = await s.JobAsync(continuation.JobId);
            (job.State, job.BatchId).Should().Be((JobState.Enqueued, batch.Id));
            var created = (await s.HistoryAsync(job.Id)).Should().ContainSingle().Which;
            (created.From, created.To, created.Reason, created.Node)
                .Should().Be(((JobState?)null, JobState.Enqueued, JobTransitionReason.BatchSucceeded, ContinuationStore.Client));
        }

        var claimed = new[] { await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct), await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct) };
        claimed.Select(c => c?.Job.Id).Should().BeEquivalentTo(creation.Continuations.Select(c => (JobId?)c.JobId));
        (await s.JobAsync(holder)).BatchId.Should().BeNull();
    }

    public static async Task TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWriteAsync(ContinuationStore s, MemberEnd end)
    {
        var b = await CreateAsync(s, [Member(), Member(AttemptsFor(end))], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        var (onSucceeded, onCompleted) = (b.Continuations[0], b.Continuations[1]);
        var first = await SucceedAsync(s, b.Members[0]);
        (first.Batches.Count, first.Jobs.Count).Should().Be((0, 0), "a member is still unfinished");
        var (finish, node) = await PrepareEndAsync(s, b.Members[1], end);

        // Read again once the end is prepared: preparing it may pass time, which moves a stored creation time back on a
        // store that passes time so.
        var open = await BatchAsync(s, b.Id);
        open.State.Should().Be(BatchState.Open, "the member has not finished yet");
        var before = await s.Store.GetUtcNowAsync(Ct);

        var resolved = await finish();

        var succeeded = end == MemberEnd.Succeeded;
        var batch = await BatchAsync(s, b.Id);
        (batch.State, batch.Name, batch.MemberCount, batch.CreatedAt)
            .Should().Be((succeeded ? BatchState.Succeeded : BatchState.Completed, BatchName, 2, open.CreatedAt));
        resolved.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(batch, "the write reports the batch as it left it");
        var memberAt = IsDelete(end) ? (DateTimeOffset?)null : (await s.HistoryAsync(b.Members[1]))[^1].At;
        await ShouldBeReleasedAsync(
            s, resolved, succeeded ? [onSucceeded, onCompleted] : [onCompleted],
            succeeded ? JobTransitionReason.BatchSucceeded : JobTransitionReason.BatchCompleted, node, before, memberAt);
        if (!succeeded)
        {
            (await s.JobAsync(onSucceeded)).State.Should().Be(JobState.Awaiting, "a completed batch can still succeed");
            (await s.HistoryAsync(onSucceeded)).Should().ContainSingle();
        }

        if (IsDelete(end))
        {
            (await s.Store.GetJobAsync(b.Members[1], Ct)).Should().BeNull();
        }
    }

    public static async Task AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompletedAsync(ContinuationStore s, MemberEnd end)
    {
        var b = await CreateAsync(s, [Member(AttemptsFor(end)), Member()], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        var (onSucceeded, onCompleted) = (b.Continuations[0], b.Continuations[1]);

        // An unroutable member must be the only enqueued job, so the other one is held meanwhile.
        ClaimedJob? other = NeedsUnroutable(end) ? await s.ClaimAsync(b.Members[1]) : null;
        var (finish, _) = await PrepareEndAsync(s, b.Members[0], end);
        var resolved = await finish();
        (resolved.Batches.Count, resolved.Jobs.Count).Should().Be((0, 0), "the other member is still unfinished");
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Open);

        other ??= await s.ClaimAsync(b.Members[1]);
        var last = (await s.Store.EndRunAsync(b.Members[1], other.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations;

        var succeeded = end == MemberEnd.Succeeded;
        var batch = await BatchAsync(s, b.Id);
        batch.State.Should().Be(
            succeeded ? BatchState.Succeeded : BatchState.Completed,
            "a member that was dead-lettered, cancelled or deleted, also one deleted after it succeeded, did not succeed");
        last.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(batch);
        await ShouldBeReleasedAsync(
            s, last, succeeded ? [onSucceeded, onCompleted] : [onCompleted],
            succeeded ? JobTransitionReason.BatchSucceeded : JobTransitionReason.BatchCompleted, "runner", null,
            (await s.HistoryAsync(b.Members[1]))[^1].At);
        if (!succeeded)
        {
            (await s.JobAsync(onSucceeded)).State.Should().Be(JobState.Awaiting, "a completed batch can still succeed");
        }
    }

    public static async Task AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDidAsync(
        ContinuationStore s, JobState unfinished)
    {
        var b = await CreateAsync(s, [Member(), Member(1), Member()], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        var writes = new List<ResolvedContinuations>
        {
            await SucceedAsync(s, b.Members[0]),
            await DeadLetterAsync(s, b.Members[1]),
        };
        var third = b.Members[2];
        switch (unfinished)
        {
            case JobState.Processing:
                await s.ClaimAsync(third);
                break;
            case JobState.Failed:
                var claim = await s.ClaimAsync(third);
                writes.Add((await s.Store.EndRunAsync(third, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct))!.Continuations);
                break;
            case JobState.Unroutable:
                await s.MakeUnroutableAsync(third);
                break;
        }

        (await s.JobAsync(third)).State.Should().Be(unfinished);
        writes.Should().OnlyContain(w => w.Batches.Count == 0 && w.Jobs.Count == 0, "no write moved the batch while a member is unfinished");
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Open);
        foreach (var continuation in b.Continuations)
        {
            (await s.JobAsync(continuation)).State.Should().Be(JobState.Awaiting);
            (await s.HistoryAsync(continuation)).Should().ContainSingle();
        }

        (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct)).Should().BeNull();
    }

    public static async Task ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaitsAsync(
        ContinuationStore s, bool cancelled)
    {
        var b = await CreateAsync(s, [Member(), Member(1)], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        var (onSucceeded, onCompleted) = (b.Continuations[0], b.Continuations[1]);
        await SucceedAsync(s, b.Members[0]);
        var failed = b.Members[1];
        var completing = cancelled ? (await s.Store.CancelJobAsync(failed, "operator", Ct))!.Continuations : await DeadLetterAsync(s, failed);
        completing.Batches.Select(x => x.State).Should().Equal(BatchState.Completed);
        completing.Jobs.Select(j => j.Id).Should().Equal(onCompleted);

        (await s.Store.RequeueJobAsync(failed, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Completed, "a requeue moves no batch");
        var resolved = await SucceedAsync(s, failed);

        var batch = await BatchAsync(s, b.Id);
        batch.State.Should().Be(BatchState.Succeeded, "every member it was created with has now succeeded");
        resolved.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(batch);
        await ShouldBeReleasedAsync(s, resolved, [onSucceeded], JobTransitionReason.BatchSucceeded, "runner", null, (await s.HistoryAsync(failed))[^1].At);
        var completed = (await s.HistoryAsync(onCompleted)).Where(t => t is { From: JobState.Awaiting, To: JobState.Enqueued }).ToList();
        completed.Should().ContainSingle("the OnBatchCompleted continuation was released once, when the batch completed")
            .Which.Reason.Should().Be(JobTransitionReason.BatchCompleted);
    }

    public static async Task ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompletedAsync(
        ContinuationStore s, bool deleted)
    {
        var b = await CreateAsync(s, [Member(1), Member()], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        var (onSucceeded, onCompleted) = (b.Continuations[0], b.Continuations[1]);
        var (lost, kept) = (b.Members[0], b.Members[1]);
        if (deleted)
        {
            (await s.Store.DeleteJobAsync(lost, "operator", Ct)).Should().NotBeNull();
            await SucceedAsync(s, kept);
        }
        else
        {
            await DeadLetterAsync(s, lost);
            await SucceedAsync(s, kept);
        }

        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Completed);
        var again = deleted ? kept : lost;
        var writes = new List<ResolvedContinuations>();
        for (var round = 0; round < 2; round++)
        {
            (await s.Store.RequeueJobAsync(again, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
            writes.Add(deleted ? await SucceedAsync(s, again) : round == 0 ? await DeadLetterAsync(s, again) : (await s.Store.CancelJobAsync(again, "operator", Ct))!.Continuations);
        }

        writes.Should().OnlyContain(w => w.Batches.Count == 0 && w.Jobs.Count == 0, "a completed batch is never completed again");
        (await BatchAsync(s, b.Id)).State.Should().Be(
            BatchState.Completed, deleted ? "a deleted member counts as not succeeded for ever" : "the requeued member did not succeed");
        (await s.HistoryAsync(onCompleted)).Should().HaveCount(2, "it was released once");
        (await s.JobAsync(onSucceeded)).State.Should().Be(JobState.Awaiting);
        (await s.HistoryAsync(onSucceeded)).Should().ContainSingle();
    }

    public static async Task ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothingAsync(ContinuationStore s)
    {
        var b = await CreateAsync(s, [Member(1), Member()], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        await SucceedAsync(s, b.Members[0]);
        (await SucceedAsync(s, b.Members[1])).Jobs.Select(j => j.Id).Should().BeEquivalentTo(b.Continuations);
        var member = b.Members[0];
        var writes = new List<ResolvedContinuations>();

        (await s.Store.RequeueJobAsync(member, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Succeeded);
        writes.Add(await DeadLetterAsync(s, member));
        (await s.Store.RequeueJobAsync(member, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        writes.Add((await s.Store.CancelJobAsync(member, "operator", Ct))!.Continuations);
        (await s.Store.RequeueJobAsync(member, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        writes.Add(await SucceedAsync(s, member));
        writes.Add((await s.Store.DeleteJobAsync(b.Members[1], "operator", Ct))!.Continuations);

        writes.Should().OnlyContain(w => w.Batches.Count == 0 && w.Jobs.Count == 0, "a succeeded batch never moves again");
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Succeeded);
        foreach (var continuation in b.Continuations)
        {
            var history = await s.HistoryAsync(continuation);
            history.Count(t => t.To == JobState.Enqueued).Should().Be(1, "each continuation is released once");
        }
    }

    public static async Task ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletesAsync(
        ContinuationStore s, bool batchSucceeds)
    {
        var b = await CreateAsync(
            s, [Member(1)], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted, ContinuationCondition.OnBatchCompleted);
        var cancelled = b.Continuations[batchSucceeds ? 0 : 1];
        var cancellation = await s.Store.CancelJobAsync(cancelled, "operator", Ct);
        (cancellation!.PreviousState, cancellation.Job.State).Should().Be((JobState.Awaiting, JobState.Cancelled));

        var resolved = batchSucceeds ? await SucceedAsync(s, b.Members[0]) : await DeadLetterAsync(s, b.Members[0]);

        var released = batchSucceeds ? new[] { b.Continuations[1], b.Continuations[2] } : [b.Continuations[2]];
        resolved.Jobs.Select(j => j.Id).Should().BeEquivalentTo(released, "a continuation that no longer awaits is never moved by its batch");
        (await s.JobAsync(cancelled)).State.Should().Be(JobState.Cancelled);
        var history = await s.HistoryAsync(cancelled);
        (history.Count, history[^1].Reason, history[^1].Node).Should().Be((2, JobTransitionReason.Cancelled, "operator"));
    }

    public static async Task DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwaitAsync(
        ContinuationStore s, JobState parentState)
    {
        var p = await s.CreateAsync(parentState, maxAttempts: 1);
        var c = await s.AddAwaitingAsync(p, ContinuationCondition.OnSuccess);
        var below = await s.AddAwaitingAsync(c, ContinuationCondition.OnFailure);
        var further = await s.AddAwaitingAsync(below, ContinuationCondition.OnCompletion);
        var cancelledByOperator = await s.AddAwaitingAsync(p, ContinuationCondition.OnSuccess);
        await s.Store.CancelJobAsync(cancelledByOperator, "operator", Ct);
        JobId? released = parentState == JobState.DeadLettered ? (await s.AddAsync(p, ContinuationCondition.OnFailure))!.JobId : null;
        var before = await s.Store.GetUtcNowAsync(Ct);

        var deletion = await s.Store.DeleteJobAsync(p, "deleter", Ct);

        (deletion!.Job.Id, deletion.Job.State).Should().Be((p, parentState), "the call answers the job as it found it");
        (await s.Store.GetJobAsync(p, Ct)).Should().BeNull();
        deletion.Continuations.Batches.Should().BeEmpty();
        deletion.Continuations.Jobs.Select(j => j.Id).Should().Equal([c, below, further], "each continuation is listed after the one it continues");
        foreach (var (id, reason) in new[] { (c, JobTransitionReason.ParentRemoved), (below, JobTransitionReason.ParentCancelled), (further, JobTransitionReason.ParentCancelled) })
        {
            var job = await s.JobAsync(id);
            job.State.Should().Be(JobState.Cancelled);
            deletion.Continuations.Jobs.Single(j => j.Id == id).Should().BeEquivalentTo(job);
            var cancelled = (await s.HistoryAsync(id))[^1];
            (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node).Should().Be((JobState.Awaiting, JobState.Cancelled, reason, "deleter"));
            cancelled.At.Should().BeOnOrAfter(before);
        }

        (await s.HistoryAsync(cancelledByOperator)).Should().HaveCount(2, "a continuation an operator cancelled is unchanged");
        if (released is { } enqueued)
        {
            (await s.JobAsync(enqueued)).State.Should().Be(JobState.Enqueued, "an enqueued continuation is unchanged");
            (await s.HistoryAsync(enqueued)).Should().ContainSingle();
        }

        var (running, _) = await s.ProcessingAsync();
        var waiting = await s.AddAwaitingAsync(running, ContinuationCondition.OnSuccess);
        var refused = await s.Store.DeleteJobAsync(running, "deleter", Ct);
        (refused!.Job.State, refused.Continuations.Jobs.Count).Should().Be((JobState.Processing, 0), "a processing job is not deleted");
        (await s.JobAsync(waiting)).State.Should().Be(JobState.Awaiting);
    }

    public static async Task DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothingAsync(ContinuationStore s)
    {
        var (p, claim) = await s.ProcessingAsync();
        var c = await s.AddAwaitingAsync(p, ContinuationCondition.OnSuccess);
        var d = await s.AddAwaitingAsync(c, ContinuationCondition.OnSuccess);
        var e = await s.AddAwaitingAsync(d, ContinuationCondition.OnFailure);

        var deletion = await s.Store.DeleteJobAsync(c, "deleter", Ct);

        deletion!.Job.State.Should().Be(JobState.Awaiting);
        deletion.Continuations.Jobs.Select(j => (j.Id, j.State)).Should().Equal((d, JobState.Cancelled), (e, JobState.Cancelled));
        (await LastAsync(s, d)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentRemoved, "deleter"));
        (await LastAsync(s, e)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled, "deleter"));
        (await s.Store.EndRunAsync(p, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations.Jobs.Should().BeEmpty("its continuation is gone");
    }

    public static async Task RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStepAsync(ContinuationStore s)
    {
        var p = await s.CreateAsync(JobState.DeadLettered);
        var c = await s.AddAwaitingAsync(p, ContinuationCondition.OnSuccess);
        var below = await s.AddAwaitingAsync(c, ContinuationCondition.OnCompletion);
        var released = (await s.AddAsync(p, ContinuationCondition.OnFailure))!.JobId;
        await s.AgeAsync(p, Month + TimeSpan.FromMinutes(1));
        var before = await s.Store.GetUtcNowAsync(Ct);

        var removal = await s.Store.RemoveExpiredJobsAsync(Week, Week, Month, 100, Cleaner, Ct);

        removal.Jobs.Select(j => j.Id).Should().Contain(p).And.NotContain([c, below, released]);
        removal.Continuations.Batches.Should().BeEmpty();
        removal.Continuations.Jobs.Select(j => (j.Id, j.State)).Should().Equal((c, JobState.Cancelled), (below, JobState.Cancelled));
        (await LastAsync(s, c)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentRemoved, Cleaner));
        (await LastAsync(s, below)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled, Cleaner));
        (await s.HistoryAsync(c))[^1].At.Should().BeOnOrAfter(before);
        (await s.JobAsync(released)).State.Should().Be(JobState.Enqueued, "an enqueued continuation is unchanged");
        (await s.HistoryAsync(released)).Should().ContainSingle();
    }

    public static async Task DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStepAsync(ContinuationStore s)
    {
        var b = await CreateAsync(s, [Member(), Member()], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        await SucceedAsync(s, b.Members[0]);
        var deleted = b.Members[1];
        var own = await s.AddAwaitingAsync(deleted, ContinuationCondition.OnSuccess);

        var deletion = await s.Store.DeleteJobAsync(deleted, "deleter", Ct);

        var batch = await BatchAsync(s, b.Id);
        batch.State.Should().Be(BatchState.Completed, "a deleted member counts as finished and not succeeded");
        deletion!.Continuations.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(batch);
        deletion.Continuations.Jobs.Select(j => (j.Id, j.State)).Should().BeEquivalentTo([(own, JobState.Cancelled), (b.Continuations[1], JobState.Enqueued)]);
        (await LastAsync(s, own)).Should().Be((JobState.Cancelled, JobTransitionReason.ParentRemoved, "deleter"));
        (await LastAsync(s, b.Continuations[1])).Should().Be((JobState.Enqueued, JobTransitionReason.BatchCompleted, "deleter"));
        (await s.JobAsync(b.Continuations[0])).State.Should().Be(JobState.Awaiting);
    }

    public static async Task RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOneAsync(
        ContinuationStore s, BatchState state)
    {
        IReadOnlyList<NewJob> members = state == BatchState.Open ? [Member(1), Member(), Member()] : [Member(state == BatchState.Completed ? 1 : 5), Member()];
        var b = await CreateAsync(s, members, ContinuationCondition.OnBatchCompleted);
        var finished = new List<JobId> { b.Members[0], b.Members[1] };
        if (state == BatchState.Succeeded)
        {
            await SucceedAsync(s, b.Members[0]);
        }
        else
        {
            await DeadLetterAsync(s, b.Members[0]);
        }

        await SucceedAsync(s, b.Members[1]);
        (await BatchAsync(s, b.Id)).State.Should().Be(state);
        var continuation = b.Continuations[0];
        if (state != BatchState.Open)
        {
            await SucceedAsync(s, continuation);
            finished.Add(continuation);
        }

        foreach (var id in finished)
        {
            await s.AgeAsync(id, Month + TimeSpan.FromMinutes(1));
        }

        var removed = (await s.Store.RemoveExpiredJobsAsync(Week, Week, Month, 100, Cleaner, Ct)).Jobs.Select(j => j.Id).ToList();

        if (state == BatchState.Succeeded)
        {
            removed.Should().BeEquivalentTo(finished, "a succeeded batch holds no member back");
            var batch = await BatchAsync(s, b.Id);
            (batch.State, batch.MemberCount).Should().Be((BatchState.Succeeded, 2), "the batch record waits for the removal of batches");
        }
        else
        {
            removed.Should().NotContain(b.Members, $"a batch that is {state} keeps its members, so it can still complete or succeed");
            foreach (var member in b.Members.Take(2))
            {
                (await s.Store.GetJobAsync(member, Ct)).Should().NotBeNull();
            }

            if (state == BatchState.Completed)
            {
                removed.Should().Contain(continuation, "a batch continuation is no member");
            }
        }
    }

    public static async Task AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaitsAsync(
        ContinuationStore s, BatchState state)
    {
        var completed = state == BatchState.Completed;
        var b = await CreateAsync(
            s, [Member(), Member(completed ? 1 : 5), Member()], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
        var (onSucceeded, onCompleted) = (b.Continuations[0], b.Continuations[1]);
        var belowBatchContinuation = await s.AddAwaitingAsync(onSucceeded, ContinuationCondition.OnSuccess);
        var (first, second, third) = (b.Members[0], b.Members[1], b.Members[2]);
        var claim = await s.ClaimAsync(first);
        await s.Store.EndRunAsync(first, claim.LeaseToken, "runner", RunOutcome.Succeeded(new Dictionary<string, string>(StringComparer.Ordinal) { ["cursor"] = "\"42\"" }), Ct);
        await s.Store.AddAsync(first, IJobIndex.TagIndex, Tag, Ct);
        await s.Store.AddAsync(second, "correlation", "order-7", Ct);
        var own = await s.AddAwaitingAsync(second, ContinuationCondition.OnSuccess);
        var belowOwn = await s.AddAwaitingAsync(own, ContinuationCondition.OnCompletion);
        if (completed)
        {
            await DeadLetterAsync(s, second);
            await s.Store.CancelJobAsync(third, "operator", Ct);
        }
        else
        {
            await SucceedAsync(s, second);
            await SucceedAsync(s, third);
        }

        (await BatchAsync(s, b.Id)).State.Should().Be(state);
        foreach (var member in b.Members)
        {
            await s.AgeAsync(member, RetentionOf((await s.JobAsync(member)).State) + TimeSpan.FromMinutes(1));
        }

        var found = await BatchAsync(s, b.Id);
        var members = new List<JobInfo>();
        foreach (var member in b.Members)
        {
            members.Add(await s.JobAsync(member));
        }

        var before = await s.Store.GetUtcNowAsync(Ct);

        var removals = await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct);

        var removal = removals.Should().ContainSingle().Which;
        removal.Batch.Should().BeEquivalentTo(found, "the call answers the batch as it found it");
        removal.Members.Should().BeEquivalentTo(members, "the call answers each member as it found it");
        (await s.Store.GetBatchAsync(b.Id, Ct)).Should().BeNull();
        foreach (var member in b.Members)
        {
            (await s.Store.GetJobAsync(member, Ct)).Should().BeNull("member {0} goes with its batch", member);
            (await s.Store.GetJobHistoryAsync(member, Ct)).Should().BeNull("its history goes with it");
        }

        (await s.Store.QueryAsync(IJobIndex.TagIndex, Tag, new JobIndexPage(10), Ct)).Should().BeEmpty("every index entry goes with its job");
        (await s.Store.CountAsync("correlation", "order-7", Ct)).Should().Be(0);

        // In a succeeded batch every member succeeded, which released the second's OnSuccess continuation, and the batch
        // released its own: nothing is left awaiting. A completed batch leaves both awaiting, and the ones below them.
        List<(JobId Id, JobTransitionReason Reason)> cancelled = completed
            ? [(own, JobTransitionReason.ParentRemoved), (belowOwn, JobTransitionReason.ParentCancelled),
                (onSucceeded, JobTransitionReason.BatchRemoved), (belowBatchContinuation, JobTransitionReason.ParentCancelled)]
            : [];
        removal.Continuations.Batches.Should().BeEmpty();
        var listed = removal.Continuations.Jobs.Select(j => j.Id).ToList();
        listed.Should().BeEquivalentTo(cancelled.Select(c => c.Id));
        if (completed)
        {
            listed.IndexOf(belowOwn).Should().BeGreaterThan(listed.IndexOf(own), "a continuation is listed after the one it continues");
            listed.IndexOf(belowBatchContinuation).Should().BeGreaterThan(listed.IndexOf(onSucceeded));
        }
        else
        {
            (await s.JobAsync(own)).State.Should().Be(JobState.Enqueued, "a continuation that no longer awaits is unchanged");
            (await s.JobAsync(belowOwn)).State.Should().Be(JobState.Awaiting, "its parent, the released continuation, is still stored");
        }

        foreach (var (id, reason) in cancelled)
        {
            var job = await s.JobAsync(id);
            removal.Continuations.Jobs.Single(j => j.Id == id).Should().BeEquivalentTo(job);
            var last = (await s.HistoryAsync(id))[^1];
            (last.From, last.To, last.Reason, last.Node).Should().Be((JobState.Awaiting, JobState.Cancelled, reason, Cleaner), "job {0}", id);
            last.At.Should().BeOnOrAfter(before);
        }

        var released = await s.JobAsync(onCompleted);
        (released.State, released.BatchId).Should().Be((JobState.Enqueued, b.Id), "a batch continuation is no member, and keeps its batch's id");
        (await s.HistoryAsync(onCompleted)).Should().HaveCount(2);
        if (!completed)
        {
            (await s.JobAsync(belowBatchContinuation)).State.Should().Be(JobState.Awaiting, "its parent, a released batch continuation, is still stored");
        }

        (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().BeEmpty("a batch is removed once");
    }

    public static async Task ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeftAsync(ContinuationStore s)
    {
        var b = await CreateAsync(s, [Member(), Member()], ContinuationCondition.OnBatchSucceeded);
        await SucceedAsync(s, b.Members[0]);
        await SucceedAsync(s, b.Members[1]);
        foreach (var member in b.Members)
        {
            await s.AgeAsync(member, Week + TimeSpan.FromMinutes(1));
        }

        var jobs = await s.Store.RemoveExpiredJobsAsync(Week, Week, Month, 100, Cleaner, Ct);
        jobs.Jobs.Select(j => j.Id).Should().BeEquivalentTo(b.Members);
        var found = await BatchAsync(s, b.Id);

        var removals = await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct);

        var removal = removals.Should().ContainSingle().Which;
        removal.Batch.Should().BeEquivalentTo(found);
        removal.Members.Should().BeEmpty("retention had removed every member already");
        removal.Continuations.Jobs.Should().BeEmpty("its continuation was released, not left awaiting");
        (await s.Store.GetBatchAsync(b.Id, Ct)).Should().BeNull("the batch record goes with the last of its members");
        (await s.JobAsync(b.Continuations[0])).State.Should().Be(JobState.Enqueued);
    }

    public static async Task AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIsAsync(ContinuationStore s, JobState lastState)
    {
        var b = await CreateAsync(s, [Member(1), Member(1)]);
        await DeadLetterAsync(s, b.Members[0]);
        await s.AgeAsync(b.Members[0], Month + TimeSpan.FromMinutes(1));
        var last = b.Members[1];
        switch (lastState)
        {
            case JobState.Succeeded:
                await SucceedAsync(s, last);
                break;
            case JobState.DeadLettered:
                await DeadLetterAsync(s, last);
                break;
            default:
                await s.Store.CancelJobAsync(last, "operator", Ct);
                break;
        }

        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Completed);
        await s.AgeAsync(last, RetentionOf(lastState) - TimeSpan.FromHours(1));

        (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().BeEmpty(
            "member {0} has not been {1} for longer than that state's retention", last, lastState);
        (await s.Store.RemoveExpiredJobsAsync(Week, Week, Month, 100, Cleaner, Ct)).Jobs.Should().BeEmpty("a completed batch keeps its members");
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Completed);
        (await s.Store.GetJobAsync(b.Members[0], Ct)).Should().NotBeNull("nothing of the batch is removed");

        await s.AgeAsync(last, RetentionOf(lastState) + TimeSpan.FromMinutes(1));

        (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().ContainSingle()
            .Which.Members.Select(m => m.Id).Should().BeEquivalentTo(b.Members);
    }

    public static async Task ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinishAsync(ContinuationStore s)
    {
        var b = await CreateAsync(s, [Member(), Member(1)], ContinuationCondition.OnBatchSucceeded);
        await SucceedAsync(s, b.Members[0]);
        var requeued = b.Members[1];
        await DeadLetterAsync(s, requeued);
        foreach (var member in b.Members)
        {
            await s.AgeAsync(member, Month + TimeSpan.FromMinutes(1));
        }

        (await s.Store.RequeueJobAsync(requeued, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await RemoveBatchesAsync(s)).Should().BeEmpty("the requeued member is enqueued");
        var claim = await s.ClaimAsync(requeued);
        (await RemoveBatchesAsync(s)).Should().BeEmpty("the requeued member is processing");
        await s.Store.EndRunAsync(requeued, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct);
        (await RemoveBatchesAsync(s)).Should().BeEmpty("the requeued member failed and waits for its retry");
        await s.Store.CancelJobAsync(requeued, "operator", Ct);
        (await RemoveBatchesAsync(s)).Should().BeEmpty("the member finished again just now, so its retention counts from then");
        (await BatchAsync(s, b.Id)).State.Should().Be(BatchState.Completed);
        (await s.JobAsync(b.Continuations[0])).State.Should().Be(JobState.Awaiting);

        await s.AgeAsync(requeued, Week + TimeSpan.FromMinutes(1));

        var removal = (await RemoveBatchesAsync(s)).Should().ContainSingle().Which;
        removal.Members.Select(m => m.Id).Should().BeEquivalentTo(b.Members);
        (await LastAsync(s, b.Continuations[0])).Should().Be((JobState.Cancelled, JobTransitionReason.BatchRemoved, Cleaner));
    }

    public static async Task ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBackAsync(ContinuationStore s)
    {
        var b = await CreateAsync(s, [Member(), Member(1)]);
        (await s.Store.DeleteJobAsync(b.Members[0], "deleter", Ct)).Should().NotBeNull();
        await DeadLetterAsync(s, b.Members[1]);
        await s.AgeAsync(b.Members[1], Month + TimeSpan.FromMinutes(1));
        var found = await s.JobAsync(b.Members[1]);

        var removal = (await RemoveBatchesAsync(s)).Should().ContainSingle().Which;

        (removal.Batch.State, removal.Batch.MemberCount).Should().Be((BatchState.Completed, 2), "the member count never changes");
        removal.Members.Should().ContainSingle().Which.Should().BeEquivalentTo(found);
        (await s.Store.GetJobAsync(b.Members[1], Ct)).Should().BeNull();
    }

    public static async Task ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOneAsync(ContinuationStore s)
    {
        var sizes = new[] { 2, 3, 1, 5, 1, 1, 1 };
        var batches = new List<Created>();
        foreach (var size in sizes)
        {
            batches.Add(await CreateAsync(s, [.. Enumerable.Range(0, size).Select(_ => Member())]));
        }

        foreach (var member in batches.SelectMany(b => b.Members))
        {
            await SucceedAsync(s, member);
        }

        foreach (var member in batches.SelectMany(b => b.Members))
        {
            await s.AgeAsync(member, Week + TimeSpan.FromMinutes(1));
        }

        var calls = new List<IReadOnlyList<string>>();
        foreach (var maxCount in new[] { 4, 4, 4, 2, 2, 2 })
        {
            var removals = await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, maxCount, Cleaner, Ct);
            calls.Add([.. removals.Select(r => r.Batch.Id)]);
            removals.Should().AllSatisfy(r => r.Members.Should().HaveCount(r.Batch.MemberCount, "a batch is removed whole"));
        }

        string[] Ids(params int[] at) => [.. at.Select(i => batches[i].Id)];
        calls.Should().BeEquivalentTo(
            new[] { Ids(0), Ids(1, 2), Ids(3), Ids(4, 5), Ids(6), Ids() },
            o => o.WithStrictOrdering(),
            "2 members fit in 4, 3 and 1 fill 4, 5 alone exceed it but one batch is always removed, and no more than maxCount batches go");
        foreach (var batch in batches)
        {
            (await s.Store.GetBatchAsync(batch.Id, Ct)).Should().BeNull();
        }
    }

    public static async Task RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNullAsync(ContinuationStore s)
    {
        var b = await CreateAsync(s, [Member()]);
        await SucceedAsync(s, b.Members[0]);
        await s.AgeAsync(b.Members[0], Week + TimeSpan.FromMinutes(1));
        var refused = new (string What, Func<Task> Call, Type Exception)[]
        {
            ("a zero succeeded retention", () => s.Store.RemoveExpiredBatchesAsync(TimeSpan.Zero, Week, Month, 10, Cleaner, Ct), typeof(ArgumentOutOfRangeException)),
            ("a negative cancelled retention", () => s.Store.RemoveExpiredBatchesAsync(Week, TimeSpan.FromDays(-1), Month, 10, Cleaner, Ct), typeof(ArgumentOutOfRangeException)),
            ("a zero dead-lettered retention", () => s.Store.RemoveExpiredBatchesAsync(Week, Week, TimeSpan.Zero, 10, Cleaner, Ct), typeof(ArgumentOutOfRangeException)),
            ("a max count of 0", () => s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 0, Cleaner, Ct), typeof(ArgumentOutOfRangeException)),
            ("no node", () => s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 10, null!, Ct), typeof(ArgumentNullException)),
            ("a node id that is not valid", () => s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 10, "", Ct), typeof(ArgumentException)),
        };
        foreach (var (what, call, exception) in refused)
        {
            (await call.Should().ThrowAsync<ArgumentException>($"{what} is refused")).Which.Should().BeOfType(exception, what);
        }

        (await s.Store.GetBatchAsync(b.Id, Ct)).Should().NotBeNull("a refused call removes nothing");
        (await s.Store.GetBatchAsync("9000000000000000000", Ct)).Should().BeNull("no batch has that id");
        (await s.Store.GetBatchAsync("no-such-batch", Ct)).Should().BeNull();
        (await RemoveBatchesAsync(s)).Should().ContainSingle();
        (await s.Store.GetBatchAsync(b.Id, Ct)).Should().BeNull("a removed batch reads as no batch");
    }

    public static NewJob Member(int maxAttempts = 5, string? key = null, DuplicatePolicy policy = DuplicatePolicy.Ignore, JobId? parentId = null) =>
        new(ContinuationStore.Name, ContinuationStore.Payload, MemberQueue, parentId: parentId, maxAttempts: maxAttempts, uniqueKey: key, duplicatePolicy: policy);

    public static JobClaim MemberClaim(string node = "node-b") => new(node, [MemberQueue], [ContinuationStore.Name], ContinuationStore.Lease);

    public static TimeSpan RetentionOf(JobState state) => state == JobState.DeadLettered ? Month : Week;

    private static NewJob Timed(TimeSpan? delay = null, DateTimeOffset? at = null) =>
        new(ContinuationStore.Name, ContinuationStore.Payload, MemberQueue, scheduledAt: at, delay: delay);

    private static int AttemptsFor(MemberEnd end) =>
        end is MemberEnd.AttemptsExhausted or MemberEnd.RecoveredAtLastAttempt or MemberEnd.DeletedDeadLettered ? 1 : 5;

    private static bool IsDelete(MemberEnd end) => end.ToString().StartsWith("Deleted", StringComparison.Ordinal);

    private static bool NeedsUnroutable(MemberEnd end) => end is MemberEnd.CancelledUnroutable or MemberEnd.DeletedUnroutable;

    private static async Task<Created> CreateAsync(ContinuationStore s, IReadOnlyList<NewJob> members, params ContinuationCondition[] conditions)
    {
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, members, [.. conditions.Select(c => new NewBatchContinuation(ContinuationStore.Child(), c))]),
            ContinuationStore.Client,
            Ct);
        creation.BatchId.Should().NotBeNull();
        creation.Members.Concat(creation.Continuations).Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        var batch = await BatchAsync(s, creation.BatchId!);
        return new Created(batch.Id, [.. creation.Members.Select(c => c.JobId)], [.. creation.Continuations.Select(c => c.JobId)], batch.CreatedAt);
    }

    private static async Task<BatchInfo> BatchAsync(ContinuationStore s, string id) =>
        await s.Store.GetBatchAsync(id, Ct) ?? throw new InvalidOperationException($"The store has no batch {id}.");

    private static Task<IReadOnlyList<BatchRemoval>> RemoveBatchesAsync(ContinuationStore s) =>
        s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct);

    private static async Task<ResolvedContinuations> SucceedAsync(ContinuationStore s, JobId id)
    {
        var claim = await s.ClaimAsync(id);
        return (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations;
    }

    private static async Task<ResolvedContinuations> DeadLetterAsync(ContinuationStore s, JobId id)
    {
        var claim = await s.ClaimAsync(id);
        var resolved = (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted), Ct))?.Continuations;
        (await s.JobAsync(id)).State.Should().Be(JobState.DeadLettered);
        return resolved!;
    }

    /// <summary>
    /// Asserts the write released exactly the continuations, each Enqueued with the reason, the node and, when the
    /// member's write recorded one, its time, and claimable from the child queue.
    /// </summary>
    private static async Task ShouldBeReleasedAsync(
        ContinuationStore s, ResolvedContinuations resolved, IReadOnlyList<JobId> released, JobTransitionReason reason, string node,
        DateTimeOffset? notBefore, DateTimeOffset? at)
    {
        resolved.Jobs.Select(j => j.Id).Should().BeEquivalentTo(released);
        foreach (var id in released)
        {
            var job = await s.JobAsync(id);
            job.State.Should().Be(JobState.Enqueued);
            resolved.Jobs.Single(j => j.Id == id).Should().BeEquivalentTo(job, "the write reports the continuation as it left it");
            var history = await s.HistoryAsync(id);
            history.Should().HaveCount(2);
            var moved = history[^1];
            (moved.From, moved.To, moved.Reason, moved.Node).Should().Be((JobState.Awaiting, JobState.Enqueued, reason, node), "continuation {0}", id);
            if (at is { } same)
            {
                moved.At.Should().Be(same, "the member's write released it");
            }

            if (notBefore is { } earliest)
            {
                moved.At.Should().BeOnOrAfter(earliest);
            }
        }

        var claimed = new List<JobId>();
        while (await s.Store.ClaimJobAsync(ContinuationStore.ChildClaim(), Ct) is { } claim)
        {
            claimed.Add(claim.Job.Id);
        }

        claimed.Should().Contain(released, "a released continuation can be claimed");
    }

    /// <summary>
    /// Puts the member where the end starts from, and gives the call that ends it, which answers what its write
    /// resolved, and the node that call records.
    /// </summary>
    private static async Task<(Func<Task<ResolvedContinuations>> Finish, string Node)> PrepareEndAsync(ContinuationStore s, JobId id, MemberEnd end)
    {
        Func<Task<ResolvedContinuations>> Cancel(JobState from) => async () =>
        {
            var cancellation = await s.Store.CancelJobAsync(id, "operator", Ct);
            (cancellation!.PreviousState, cancellation.Changed, cancellation.Job.State).Should().Be((from, true, JobState.Cancelled));
            return cancellation.Continuations;
        };
        Func<Task<ResolvedContinuations>> Delete(JobState from) => async () =>
        {
            var deletion = await s.Store.DeleteJobAsync(id, "deleter", Ct);
            deletion!.Job.State.Should().Be(from);
            return deletion.Continuations;
        };

        switch (end)
        {
            case MemberEnd.Succeeded:
            {
                var claim = await s.ClaimAsync(id);
                return (async () => (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))!.Continuations, "runner");
            }

            case MemberEnd.AttemptsExhausted or MemberEnd.RetryDeclined or MemberEnd.PermanentFailure or MemberEnd.Timeout:
            {
                var claim = await s.ClaimAsync(id);
                var reason = end switch
                {
                    MemberEnd.AttemptsExhausted => JobTransitionReason.AttemptsExhausted,
                    MemberEnd.RetryDeclined => JobTransitionReason.RetryDeclined,
                    MemberEnd.PermanentFailure => JobTransitionReason.PermanentFailure,
                    _ => JobTransitionReason.Timeout,
                };
                return (async () =>
                {
                    var marked = (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, reason), Ct))?.Continuations;
                    (await s.JobAsync(id)).State.Should().Be(JobState.DeadLettered);
                    return marked!;
                }, "runner");
            }

            case MemberEnd.RecoveredAtLastAttempt or MemberEnd.CancelledByRecovery:
            {
                await s.ClaimAsync(id);
                if (end == MemberEnd.CancelledByRecovery)
                {
                    var request = await s.Store.CancelJobAsync(id, "operator", Ct);
                    (request!.Job.CancellationRequested, request.Continuations.Batches.Count).Should().Be((true, 0), "a request moves nothing");
                }

                return (async () =>
                {
                    await s.ExpireLeaseAsync(id);
                    var recovery = await s.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct);
                    recovery.Select(j => (j.Id, j.State)).Should().Equal(
                        (id, end == MemberEnd.CancelledByRecovery ? JobState.Cancelled : JobState.DeadLettered));
                    return recovery.Continuations;
                }, "sweeper");
            }

            case MemberEnd.CancelledWhileProcessing:
            {
                var claim = await s.ClaimAsync(id);
                (await s.Store.CancelJobAsync(id, "operator", Ct))!.Continuations.Batches.Should().BeEmpty("a request moves nothing");
                return (async () => (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Cancelled(), Ct))!.Continuations, "runner");
            }

            case MemberEnd.CancelledEnqueued:
                return (Cancel(JobState.Enqueued), "operator");
            case MemberEnd.CancelledFailed:
                await FailForRetryAsync(s, id);
                return (Cancel(JobState.Failed), "operator");
            case MemberEnd.CancelledUnroutable:
                await s.MakeUnroutableAsync(id);
                return (Cancel(JobState.Unroutable), "operator");
            case MemberEnd.DeletedEnqueued:
                return (Delete(JobState.Enqueued), "deleter");
            case MemberEnd.DeletedFailed:
                await FailForRetryAsync(s, id);
                return (Delete(JobState.Failed), "deleter");
            case MemberEnd.DeletedUnroutable:
                await s.MakeUnroutableAsync(id);
                return (Delete(JobState.Unroutable), "deleter");
            case MemberEnd.DeletedSucceeded:
                await SucceedAsync(s, id);
                return (Delete(JobState.Succeeded), "deleter");
            case MemberEnd.DeletedDeadLettered:
                await DeadLetterAsync(s, id);
                return (Delete(JobState.DeadLettered), "deleter");
            default:
                await s.Store.CancelJobAsync(id, "operator", Ct);
                return (Delete(JobState.Cancelled), "deleter");
        }
    }

    private static async Task FailForRetryAsync(ContinuationStore s, JobId id)
    {
        var claim = await s.ClaimAsync(id);
        var failed = (await s.Store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct))?.Continuations;
        (failed!.Batches.Count, (await s.JobAsync(id)).State).Should().Be((0, JobState.Failed), "a failed attempt that will be retried moves no batch");
    }

    private static async Task<(JobState State, JobTransitionReason Reason, string Node)> LastAsync(ContinuationStore s, JobId id)
    {
        var last = (await s.HistoryAsync(id))[^1];
        return (last.To, last.Reason, last.Node);
    }

    /// <summary>A batch a check created: its id, its members' and continuations' ids in order, and when it was stored.</summary>
    private sealed record Created(string Id, IReadOnlyList<JobId> Members, IReadOnlyList<JobId> Continuations, DateTimeOffset CreatedAt);
}
