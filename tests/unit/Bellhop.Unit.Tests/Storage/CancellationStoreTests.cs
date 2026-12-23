using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The store cancelling a job for an application or operator: at once when it is not processing, as a recorded request
/// when it is, and never once it has finished; and the request's effect on how a processing job can leave processing.
/// </summary>
public sealed class CancellationStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], _lease);

    public static TheoryData<JobState> NotProcessing => new(JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Failed, JobState.Unroutable);

    [Theory]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "INV-116")]
    [MemberData(nameof(NotProcessing))]
    public async Task Cancel_OfAJobThatIsNotProcessing_CancelsItAtOnce_RecordingReasonCancelledByTheCancellingNode(JobState state)
    {
        var (store, clock) = NewStore();
        var id = Insert(store, state);
        clock.Now = ConformanceTime.Start.AddSeconds(7);

        var cancellation = await store.CancelJobAsync(id, "operator", Ct);

        cancellation.Should().NotBeNull();
        (cancellation!.PreviousState, cancellation.Changed, cancellation.Job.Id, cancellation.Job.State).Should().Be((state, true, id, JobState.Cancelled));
        cancellation.Job.Should().BeEquivalentTo(store.Job(id), "the call answers the job as it left it");
        var job = store.Job(id);
        (job.State, job.RetryAt, job.LeaseOwner, job.CancellationRequested).Should().Be((JobState.Cancelled, (DateTimeOffset?)null, (string?)null, false));
        var cancelled = store.History(id)[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.At, cancelled.Failure).Should().Be(
            (state, JobState.Cancelled, JobTransitionReason.Cancelled, "operator", clock.Now, (JobFailure?)null));
    }

    [Theory]
    [Trait("Req", "REQ-134")]
    [MemberData(nameof(NotProcessing))]
    public async Task CancelRepeated_ForACancelledJob_ChangesNothing_AndReportsItCancelled(JobState state)
    {
        var (store, _) = NewStore();
        var id = Insert(store, state);
        await store.CancelJobAsync(id, "operator", Ct);
        var before = store.History(id).Count;

        var again = await store.CancelJobAsync(id, "another-operator", Ct);

        (again!.PreviousState, again.Changed, again.Job.State).Should().Be((JobState.Cancelled, false, JobState.Cancelled));
        store.History(id).Should().HaveCount(before);
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "SCN-107")]
    [Trait("Req", "REQ-122")]
    public async Task CancelledScheduledJob_IsNeverPromoted_WhenItsScheduledAtPasses()
    {
        var (store, clock) = NewStore();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", scheduledAt: ConformanceTime.Start.AddDays(1)), "client", Ct)).JobId;
        await store.CancelJobAsync(id, "operator", Ct);

        clock.Now = ConformanceTime.Start.AddDays(2);
        var promoted = (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;

        promoted.Should().BeEmpty("a cancelled scheduled job is never promoted");
        store.Job(id).State.Should().Be(JobState.Cancelled);
        store.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Promoted);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-130")]
    public async Task CancelledFailedJob_IsNeverEnqueued_WhenItsRetryAtPasses()
    {
        var (store, clock) = NewStore();
        var id = store.InsertForTest(Plain(), JobState.Failed, retryAt: ConformanceTime.Start.AddMinutes(1), attempt: 1);
        await store.CancelJobAsync(id, "operator", Ct);

        clock.Now = ConformanceTime.Start.AddMinutes(5);

        (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().BeEmpty();
        store.Job(id).State.Should().Be(JobState.Cancelled);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-125")]
    public async Task CancelledUnroutableJob_DoesNotReturnToEnqueued_WhenAHandlerForItAppears()
    {
        var (store, _) = NewStore();
        var id = Insert(store, JobState.Unroutable);
        await store.CancelJobAsync(id, "operator", Ct);

        var returned = await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("node-b", ["PlainJob"]), 100, Ct);

        returned.Should().BeEmpty();
        store.Job(id).State.Should().Be(JobState.Cancelled);
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-123")]
    public async Task CancelledEnqueuedJob_IsNeverClaimed_AndTheJobsBehindItAre()
    {
        var (store, _) = NewStore();
        var cancelled = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var next = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        await store.CancelJobAsync(cancelled, "operator", Ct);

        var claimed = await store.ClaimJobAsync(Claim(), Ct);

        claimed!.Job.Id.Should().Be(next, "the cancelled job left the queue");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        store.Job(cancelled).State.Should().Be(JobState.Cancelled);
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    public async Task Cancel_OfAProcessingJob_RecordsTheRequest_WithNoTransition_AndLeavesItsRunAsItWas()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        var transitions = store.History(id).Count;

        var cancellation = await store.CancelJobAsync(id, "operator", Ct);

        (cancellation!.PreviousState, cancellation.Changed, cancellation.Job.State, cancellation.Job.CancellationRequested)
            .Should().Be((JobState.Processing, true, JobState.Processing, true));
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt, job.CancellationRequested)
            .Should().Be((JobState.Processing, 1, "node-a", claimed.Job.LeaseExpiresAt, true));
        store.History(id).Should().HaveCount(transitions, "a request is not a transition");
        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().NotBeNull("the run still holds the job");
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    public async Task CancelRepeated_ForAProcessingJobWithARequest_ChangesNothing()
    {
        var (store, _, id, _) = await ClaimedAsync();
        await store.CancelJobAsync(id, "operator", Ct);
        var before = store.Job(id);

        var again = await store.CancelJobAsync(id, "operator", Ct);

        (again!.PreviousState, again.Changed, again.Job.State, again.Job.CancellationRequested)
            .Should().Be((JobState.Processing, false, JobState.Processing, true));
        store.Job(id).Should().BeEquivalentTo(before);
    }

    [Theory]
    [Trait("Req", "REQ-134")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    public async Task Cancel_OfAFinishedJob_ChangesNothing_AndReportsItAsItIs(JobState state)
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        if (state == JobState.Succeeded)
        {
            await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct);
        }
        else
        {
            await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), null, JobTransitionReason.PermanentFailure), Ct);
        }

        var before = store.History(id).Count;

        var cancellation = await store.CancelJobAsync(id, "operator", Ct);

        (cancellation!.PreviousState, cancellation.Changed, cancellation.Job.State, cancellation.Job.CancellationRequested)
            .Should().Be((state, false, state, false));
        store.History(id).Should().HaveCount(before);
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    public async Task Cancel_OfAnUnknownJob_ReturnsNull()
    {
        var (store, _) = NewStore();

        (await store.CancelJobAsync(new JobId("no-such-job"), "operator", Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    public async Task CancellationRequests_AreThoseOfTheProcessingJobsTheNodeHolds_OrderedById()
    {
        var (store, _) = NewStore();
        var ids = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add((await store.CreateJobAsync(Plain(), "client", Ct)).JobId);
        }

        var other = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var enqueued = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        foreach (var _ in ids)
        {
            await store.ClaimJobAsync(Claim("node-a"), Ct);
        }

        await store.ClaimJobAsync(Claim("node-b"), Ct);
        (await store.GetCancellationRequestsAsync("node-a", Ct)).Should().BeEmpty("no request was made yet");

        await store.CancelJobAsync(ids[3], "operator", Ct);
        await store.CancelJobAsync(ids[1], "operator", Ct);
        await store.CancelJobAsync(other, "operator", Ct);
        await store.CancelJobAsync(enqueued, "operator", Ct);

        (await store.GetCancellationRequestsAsync("node-a", Ct)).Should().Equal(ids[1], ids[3]);
        (await store.GetCancellationRequestsAsync("node-b", Ct)).Should().Equal(other);
        (await store.GetCancellationRequestsAsync("node-c", Ct)).Should().BeEmpty();
        store.Job(enqueued).State.Should().Be(JobState.Cancelled, "a job that was not processing has no request: it is cancelled");
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    public async Task CancellationRequest_IsNoLongerReadForTheNode_OnceTheJobLeftProcessing_ButStaysOnTheJob()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        await store.CancelJobAsync(id, "operator", Ct);

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        (await store.GetCancellationRequestsAsync("node-a", Ct)).Should().BeEmpty();
        var job = store.Job(id);
        (job.State, job.CancellationRequested).Should().Be((JobState.Succeeded, true), "a normal return still succeeds, and the request stays recorded");
    }

    [Fact]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-117")]
    public async Task MarkCancelled_OfARequestedJob_UnderItsToken_CancelsIt_WithTheFailureAndParameters_AndKeepsTheAttempt()
    {
        var (store, clock, id, claimed) = await ClaimedAsync();
        await store.CancelJobAsync(id, "operator", Ct);
        clock.Now = ConformanceTime.Start.AddSeconds(20);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["cursor"] = "\"42\"" };

        var marked = (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(Failure(), parameters), Ct))?.Continuations;

        marked.Should().NotBeNull();
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt, job.RetryAt).Should().Be(
            (JobState.Cancelled, 1, (string?)null, (DateTimeOffset?)null, (DateTimeOffset?)null));
        job.Parameters.Should().Equal(parameters);
        var cancelled = store.History(id)[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.At).Should().Be(
            (JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, "node-a", clock.Now));
        cancelled.Failure.Should().BeEquivalentTo(Failure());
        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().BeNull("the run is stale once its job is cancelled");
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull("a cancelled job is never claimed again");
    }

    [Fact]
    [Trait("Req", "REQ-136")]
    public async Task MarkCancelled_WithNoFailure_RecordsNone_AndKeepsTheStoredParameters()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        await store.CancelJobAsync(id, "operator", Ct);
        var stored = store.Job(id).Parameters;

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct)).Should().NotBeNull();

        store.History(id)[^1].Failure.Should().BeNull("a handler that honoured its token did not fail");
        store.Job(id).Parameters.Should().Equal(stored);
    }

    [Fact]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "INV-128")]
    public async Task MarkCancelled_WithoutARequest_UnderAnotherToken_Repeated_OrForAnUnknownJob_IsRefused_AndChangesNothing()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        var before = Shape(store, id);

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct)).Should().BeNull("no cancellation was requested");
        Shape(store, id).Should().Be(before);

        await store.CancelJobAsync(id, "operator", Ct);
        var requested = Shape(store, id);
        (await store.EndRunAsync(id, "not-the-token", "node-a", RunOutcome.Cancelled(), Ct)).Should().BeNull();
        (await store.EndRunAsync(new JobId("unknown"), claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct)).Should().BeNull();
        Shape(store, id).Should().Be(requested);

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
        var cancelled = Shape(store, id);
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct)).Should().BeNull("a call whose answer was lost may be repeated");
        Shape(store, id).Should().Be(cancelled);
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-138")]
    [InlineData(10, JobTransitionReason.Failed)]
    [InlineData(10, JobTransitionReason.Timeout)]
    [InlineData(null, JobTransitionReason.Timeout)]
    public async Task AFailureThatWouldRetryOrEndItForItsTimeout_EndsItCancelled_OnceItsCancellationWasRequested(int? retrySeconds, JobTransitionReason reason)
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        TimeSpan? delay = retrySeconds is { } s ? TimeSpan.FromSeconds(s) : null;
        await store.CancelJobAsync(id, "operator", Ct);

        var ended = await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), delay, reason), Ct);

        ended!.State.Should().Be(JobState.Cancelled, "a request is never lost to Failed, or to a dead letter for the timeout");
        store.Job(id).State.Should().Be(JobState.Cancelled);
        var last = (await store.GetJobHistoryAsync(id, Ct))![^1];
        last.Reason.Should().Be(JobTransitionReason.Cancelled);
        last.Failure.Should().BeEquivalentTo(Failure(), "the attempt's failure stays in the history");
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-138")]
    [InlineData(10, JobTransitionReason.Failed, JobState.Failed)]
    [InlineData(10, JobTransitionReason.Timeout, JobState.Failed)]
    [InlineData(null, JobTransitionReason.Timeout, JobState.DeadLettered)]
    public async Task AFailureThatWouldRetryOrEndItForItsTimeout_StillLands_WithoutARequest(int? retrySeconds, JobTransitionReason reason, JobState state)
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        TimeSpan? delay = retrySeconds is { } s ? TimeSpan.FromSeconds(s) : null;

        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), delay, reason), Ct)).Should().NotBeNull();

        store.Job(id).State.Should().Be(state);
    }

    [Theory]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-190")]
    [InlineData(JobTransitionReason.AttemptsExhausted)]
    [InlineData(JobTransitionReason.RetryDeclined)]
    [InlineData(JobTransitionReason.PermanentFailure)]
    public async Task AFailureThatDeadLettersForAnotherReason_StillLands_WhenItsCancellationWasRequested(JobTransitionReason reason)
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        await store.CancelJobAsync(id, "operator", Ct);

        var marked = (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), null, reason), Ct))?.Continuations;

        marked.Should().NotBeNull("a request stops the next attempt, it does not rewrite how this one ended");
        var job = store.Job(id);
        (job.State, job.CancellationRequested).Should().Be((JobState.DeadLettered, true));
        store.History(id)[^1].Reason.Should().Be(reason);
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "SCN-122")]
    [InlineData(5, false, JobState.Enqueued)]
    [InlineData(5, true, JobState.Cancelled)]
    [InlineData(1, false, JobState.DeadLettered)]
    [InlineData(1, true, JobState.DeadLettered)]
    public async Task LeaseExpiry_CancelsARequestedJobWithAttemptsLeft_AndDeadLettersOneAtItsLastAttempt_WithReasonInterrupted(
        int maxAttempts, bool requested, JobState expected)
    {
        var (store, clock, id, claimed) = await ClaimedAsync(maxAttempts);
        if (requested)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        var recovered = await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);

        recovered.Should().ContainSingle().Which.State.Should().Be(expected);
        var job = store.Job(id);
        (job.State, job.Attempt, job.LeaseOwner).Should().Be((expected, 1, (string?)null));
        var last = store.History(id)[^1];
        (last.From, last.To, last.Reason, last.Node, last.Failure).Should().Be(
            (JobState.Processing, expected, JobTransitionReason.Interrupted, "node-b", (JobFailure?)null));
        var again = await store.ClaimJobAsync(Claim("node-b"), Ct);
        (again is not null).Should().Be(expected == JobState.Enqueued, "only a job enqueued again runs again");
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "SCN-125")]
    public async Task RecordDetachment_MarksTheClaimedTransitionOfThatAttempt_Only_AndChangesNothingElse()
    {
        var (store, clock, id, first) = await ClaimedAsync();
        clock.Now = first.Job.LeaseExpiresAt!.Value.AddSeconds(1);
        await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        var second = (await store.ClaimJobAsync(Claim("node-b"), Ct))!;
        var before = Shape(store, id);

        var recorded = await store.RecordDetachmentAsync(id, first.LeaseToken, AttemptDetachment.LeaseLost, Ct);

        recorded.Should().BeTrue("the attempt is found by its claim's token, though the job moved on");
        Shape(store, id).Should().Be(before, "the record is not a transition");
        var history = store.History(id);
        var claims = history.Where(t => t.Reason == JobTransitionReason.Claimed).ToList();
        claims.Select(t => t.Detachment).Should().Equal(AttemptDetachment.LeaseLost, null);
        history.Where(t => t.Reason != JobTransitionReason.Claimed).Should().OnlyContain(t => t.Detachment == null);
        (claims[0].Node, claims[0].From, claims[0].To).Should().Be(("node-a", JobState.Enqueued, JobState.Processing), "the rest of the transition is kept");
        (await store.RenewLeaseAsync(id, second.LeaseToken, _lease, Ct)).Should().NotBeNull("the current run is untouched");
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    public async Task RecordDetachment_KeepsTheFirstRecordOfAnAttempt()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        (await store.RecordDetachmentAsync(id, claimed.LeaseToken, AttemptDetachment.Abandoned, Ct)).Should().BeTrue();

        var again = await store.RecordDetachmentAsync(id, claimed.LeaseToken, AttemptDetachment.LeaseLost, Ct);

        again.Should().BeTrue("the attempt is recorded, by the earlier call");
        store.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(AttemptDetachment.Abandoned);
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    public async Task RecordDetachment_ForAnUnknownToken_OrJob_OrAJobNoLongerStored_IsFalse_AndChangesNothing()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        var before = store.History(id);

        (await store.RecordDetachmentAsync(id, "not-a-claim", AttemptDetachment.Abandoned, Ct)).Should().BeFalse();
        (await store.RecordDetachmentAsync(new JobId("unknown"), claimed.LeaseToken, AttemptDetachment.Abandoned, Ct)).Should().BeFalse();
        store.History(id).Should().BeEquivalentTo(before);

        store.RemoveForTest(id).Should().BeTrue();
        (await store.RecordDetachmentAsync(id, claimed.LeaseToken, AttemptDetachment.LeaseLost, Ct)).Should().BeFalse("that attempt no longer exists");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task CancellationCalls_RejectAMissingArgument_AnInvalidNodeOrReason_AndHonourCancellation()
    {
        var (store, _, id, claimed) = await ClaimedAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var token = claimed.LeaseToken;
        var before = Shape(store, id);

        await FluentActions.Awaiting(() => store.CancelJobAsync(null!, "operator", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CancelJobAsync(id, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CancelJobAsync(id, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CancelJobAsync(id, "operator", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetCancellationRequestsAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.GetCancellationRequestsAsync(" ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.GetCancellationRequestsAsync("node-a", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(null!, token, "node-a", RunOutcome.Cancelled(), Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, null!, "node-a", RunOutcome.Cancelled(), Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, null!, RunOutcome.Cancelled(), Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, " ", RunOutcome.Cancelled(), Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "node-a", RunOutcome.Cancelled(), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RecordDetachmentAsync(null!, token, AttemptDetachment.Abandoned, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RecordDetachmentAsync(id, null!, AttemptDetachment.Abandoned, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RecordDetachmentAsync(id, token, (AttemptDetachment)7, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RecordDetachmentAsync(id, token, AttemptDetachment.Abandoned, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        Shape(store, id).Should().Be(before);
        store.History(id).Should().OnlyContain(t => t.Detachment == null);
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-123")]
    public async Task CancelRacingTheClaim_EndsCancelledAndNeverClaimed_OrProcessingWithTheRequestRecorded()
    {
        var outcomes = new HashSet<JobState>();
        for (var round = 0; round < 200; round++)
        {
            var (store, _) = NewStore();
            var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
            using var start = new ManualResetEventSlim();

            var claim = Task.Run(() => { start.Wait(Ct); return store.ClaimJobAsync(Claim(), Ct); }, Ct);
            var cancel = Task.Run(() => { start.Wait(Ct); return store.CancelJobAsync(id, "operator", Ct); }, Ct);
            start.Set();
            var (claimed, cancellation) = (await claim, await cancel);

            var job = store.Job(id);
            outcomes.Add(job.State);
            if (claimed is null)
            {
                (job.State, cancellation!.PreviousState).Should().Be((JobState.Cancelled, JobState.Enqueued), $"round {round}");
                store.History(id).Should().NotContain(t => t.Reason == JobTransitionReason.Claimed);
            }
            else
            {
                (job.State, job.CancellationRequested, job.LeaseOwner, cancellation!.PreviousState)
                    .Should().Be((JobState.Processing, true, "node-a", JobState.Processing), $"round {round}: a held job is never cancelled outright");
                (await store.GetCancellationRequestsAsync("node-a", Ct)).Should().Equal(id);
            }
        }

        outcomes.Should().NotBeEmpty().And.BeSubsetOf([JobState.Cancelled, JobState.Processing]);
    }

    [Theory]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "REQ-130")]
    [InlineData(JobState.Scheduled)]
    [InlineData(JobState.Failed)]
    public async Task CancelRacingThePromotion_EndsCancelled_EitherWay(JobState state)
    {
        var previous = new HashSet<JobState>();
        for (var round = 0; round < 200; round++)
        {
            var (store, clock) = NewStore();
            var id = state == JobState.Scheduled
                ? store.InsertForTest(Plain(), state, scheduledAt: ConformanceTime.Start.AddSeconds(1))
                : store.InsertForTest(Plain(), state, retryAt: ConformanceTime.Start.AddSeconds(1), attempt: 1);
            clock.Now = ConformanceTime.Start.AddSeconds(2);
            using var start = new ManualResetEventSlim();

            var promote = Task.Run(() => { start.Wait(Ct); return store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct); }, Ct);
            var cancel = Task.Run(() => { start.Wait(Ct); return store.CancelJobAsync(id, "operator", Ct); }, Ct);
            start.Set();
            var (promoted, cancellation) = (await promote, await cancel);

            store.Job(id).State.Should().Be(JobState.Cancelled, $"round {round}");
            cancellation!.PreviousState.Should().Be(promoted.Promoted.Count == 1 ? JobState.Enqueued : state, $"round {round}");
            previous.Add(cancellation.PreviousState);
            (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull($"round {round}");
        }

        previous.Should().BeSubsetOf([state, JobState.Enqueued]);
    }

    [Fact]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-132")]
    public async Task CancelRacingALeaseExpiryRecovery_WithAttemptsLeft_EndsCancelled_EitherWay()
    {
        for (var round = 0; round < 200; round++)
        {
            var (store, clock, id, claimed) = await ClaimedAsync();
            clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
            using var start = new ManualResetEventSlim();

            var recover = Task.Run(() => { start.Wait(Ct); return store.RecoverExpiredLeasesAsync(10, "node-b", Ct); }, Ct);
            var cancel = Task.Run(() => { start.Wait(Ct); return store.CancelJobAsync(id, "operator", Ct); }, Ct);
            start.Set();
            var (recovered, cancellation) = (await recover, await cancel);

            store.Job(id).State.Should().Be(JobState.Cancelled, $"round {round}");
            var expected = cancellation!.PreviousState == JobState.Processing
                ? (JobTransitionReason.Interrupted, "node-b", JobState.Processing)
                : (JobTransitionReason.Cancelled, "operator", JobState.Enqueued);
            var last = store.History(id)[^1];
            (last.Reason, last.Node, last.From).Should().Be(expected, $"round {round}: by the recovery when the request came first, by the cancel otherwise");
            recovered.Should().ContainSingle($"round {round}");
            (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull($"round {round}");
        }
    }

    [Fact]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    public async Task Property_ARequestedJob_NeverLeavesProcessingForEnqueuedOrFailed_WhicheverWriteEndsIts()
    {
        JobTransitionReason[] reasons =
        [
            JobTransitionReason.Failed, JobTransitionReason.Timeout, JobTransitionReason.AttemptsExhausted,
            JobTransitionReason.RetryDeclined, JobTransitionReason.PermanentFailure,
        ];
        await RandomCases.ForAllAsync(200, async random =>
        {
            var maxAttempts = random.Next(1, 4);
            var (store, clock, id, claimed) = await ClaimedAsync(maxAttempts);
            var requested = random.Chance();
            if (requested)
            {
                await store.CancelJobAsync(id, "operator", Ct);
            }

            switch (random.Next(5))
            {
                case 0:
                    await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct);
                    break;
                case 1:
                    var reason = random.Pick(reasons);
                    TimeSpan? delay = reason is JobTransitionReason.Failed || (reason == JobTransitionReason.Timeout && random.Chance())
                        ? TimeSpan.FromSeconds(10)
                        : null;
                    if (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), delay, reason), Ct) is null)
                    {
                        await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(Failure()), Ct);
                    }

                    break;
                case 2:
                    await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct);
                    break;
                case 3:
                    await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.HandedBack, Ct);
                    break;
                default:
                    clock.Now = claimed.Job.LeaseExpiresAt!.Value.AddSeconds(1);
                    await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
                    break;
            }

            var ended = store.History(id).Where(t => t.From == JobState.Processing).ToList();
            ended.Should().HaveCountLessThanOrEqualTo(1, "at most one write ends the attempt");
            if (requested)
            {
                ended.Should().NotContain(t => t.To == JobState.Enqueued || t.To == JobState.Failed, "a requested job never runs again");
                ended.Where(t => t.To == JobState.Cancelled).Should().OnlyContain(
                    t => t.Reason == JobTransitionReason.Cancelled || t.Reason == JobTransitionReason.Interrupted);
            }
            else
            {
                ended.Should().NotContain(t => t.To == JobState.Cancelled, "only a request lets a run end Cancelled");
            }
        });
    }

    private static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        return (new InMemoryJobStore(clock), clock);
    }

    private static async Task<(InMemoryJobStore Store, ManualClock Clock, JobId Id, ClaimedJob Claim)> ClaimedAsync(int maxAttempts = 5)
    {
        var (store, clock) = NewStore();
        var id = (await store.CreateJobAsync(Plain(maxAttempts), "client", Ct)).JobId;
        var claimed = await store.ClaimJobAsync(Claim(), Ct);
        return (store, clock, id, claimed!);
    }

    private static JobId Insert(InMemoryJobStore store, JobState state) => state switch
    {
        JobState.Scheduled => store.InsertForTest(Plain(), state, scheduledAt: ConformanceTime.Start.AddDays(1)),
        JobState.Failed => store.InsertForTest(Plain(), state, retryAt: ConformanceTime.Start.AddMinutes(1), attempt: 1),
        _ => store.InsertForTest(Plain(), state),
    };

    private static NewJob Plain(int maxAttempts = 5) => new("PlainJob", "{}", "default", maxAttempts: maxAttempts);

    private static JobFailure Failure() => new("System.InvalidOperationException", "the run failed", "at Run()");

    private static JobShape Shape(IJobStore store, JobId id)
    {
        var job = store.Job(id);
        return new JobShape(job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt, job.RetryAt, job.CancellationRequested, store.History(id).Count);
    }

    private sealed record JobShape(
        JobState State, int Attempt, string? LeaseOwner, DateTimeOffset? LeaseExpiresAt, DateTimeOffset? RetryAt, bool CancellationRequested, int Transitions);
}
