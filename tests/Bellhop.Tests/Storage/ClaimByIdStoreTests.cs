using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.ClaimByIdThrottleStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// Claiming one given job, which Inline execution does for the job its enqueue just created, on the in-memory store. The
/// throttle cases are shared with the PostgreSQL store, see <see cref="TestSupport.ClaimByIdThrottleStoreChecks"/>.
/// </summary>
public sealed class ClaimByIdStoreTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    public static TheoryData<string> EveryControl => new(Controls);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Plain(string queue = "default", int priority = 0) => new("PlainJob", "{}", queue, priority);

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_TakesTheGivenJob_PastOlderAndHigherPriorityOnes_AsAClaimWouldTakeIt()
    {
        var clock = new ManualClock(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var older = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var urgent = (await store.CreateJobAsync(Plain(priority: 5), "client", Ct)).JobId;
        var given = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        clock.Now += TimeSpan.FromSeconds(3);

        var claimed = (await store.ClaimJobByIdAsync(given, "inline-node", Lease, Ct)).Claimed!;

        claimed.Job.Id.Should().Be(given);
        (claimed.Job.State, claimed.Job.Attempt, claimed.Job.LeaseOwner, claimed.Job.LeaseExpiresAt)
            .Should().Be((JobState.Processing, 1, "inline-node", JobNode.Start + TimeSpan.FromSeconds(63)));
        store.Job(given).Should().BeEquivalentTo(claimed.Job, "the store holds what the claim answered");
        store.History(given)[^1].Should().BeEquivalentTo(
            new { From = (JobState?)JobState.Enqueued, To = JobState.Processing, Node = "inline-node", Reason = JobTransitionReason.Claimed });
        (await store.MarkJobSucceededAsync(given, claimed.LeaseToken, "inline-node", null, Ct)).Should().NotBeNull("the token is the claim's");

        var next = new JobClaim("worker", ["default"], ["PlainJob"], Lease);
        (await store.ClaimJobAsync(next, Ct))!.Job.Id.Should().Be(urgent, "the jobs it passed are left waiting in their order");
        var last = (await store.ClaimJobAsync(next, Ct))!;
        last.Job.Id.Should().Be(older);
        last.LeaseToken.Should().NotBe(claimed.LeaseToken, "a store never issues a lease token twice");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_ClaimsNothing_ForAJobThatIsNotEnqueued_OrUnknown()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var scheduled = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromMinutes(1)), "client", Ct)).JobId;
        var processing = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobByIdAsync(processing, "node", Lease, Ct)).Claimed!;
        var succeeded = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var done = (await store.ClaimJobByIdAsync(succeeded, "node", Lease, Ct)).Claimed!;
        await store.MarkJobSucceededAsync(succeeded, done.LeaseToken, "node", null, Ct);

        (await store.ClaimJobByIdAsync(scheduled, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a scheduled job is not due");
        (await store.ClaimJobByIdAsync(processing, "other", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued, "a job has one lease owner at a time");
        (await store.ClaimJobByIdAsync(succeeded, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued);
        (await store.ClaimJobByIdAsync(new JobId("9999999999999999999"), "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.NotEnqueued);
        (store.Job(scheduled).State, store.Job(processing).LeaseOwner, store.Job(succeeded).State)
            .Should().Be((JobState.Scheduled, "node", JobState.Succeeded), "nothing changed");
        store.Job(processing).Attempt.Should().Be(claimed.Job.Attempt);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    public async Task ClaimById_IsHeldBack_ByMaintenance_APausedQueue_AndAFullConcurrencyLimit()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var first = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;
        var second = (await store.CreateJobAsync(Plain("limited"), "client", Ct)).JobId;

        await store.SetMaintenanceAsync(true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "nothing is claimed during maintenance");
        await store.SetMaintenanceAsync(false, Ct);

        await store.SetQueuePausedAsync("limited", true, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "its queue is paused");
        await store.SetQueuePausedAsync("limited", false, Ct);

        await store.SetQueueConcurrencyLimitAsync("limited", 1, Ct);
        (await store.ClaimJobByIdAsync(first, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        (await store.ClaimJobByIdAsync(second, "node", Lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls, "its queue already runs as many jobs as its limit");
        store.Job(second).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimsRacingForOneJob_ClaimItOnce()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        for (var round = 0; round < 20; round++)
        {
            var given = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;

            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => store.ClaimJobByIdAsync(given, $"node-{i}", Lease, Ct), Ct)));

            claims.Should().ContainSingle(c => c.Outcome == JobClaimByIdOutcome.Claimed, $"round {round}: a job has one lease owner at a time");
        }
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    public async Task ClaimById_RejectsInvalidArguments_AndHonoursCancellation()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(null!, "node", Lease, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, null!, Lease, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "bad\nnode", Lease, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", TimeSpan.Zero, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", TimeSpan.MaxValue, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.ClaimJobByIdAsync(id, "node", Lease, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        store.Job(id).State.Should().Be(JobState.Enqueued, "no failed call changed the job");
    }

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-134")]
    public Task ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChanges() =>
        ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChangesAsync(new MemoryContinuationStore());

    [Theory]
    [MemberData(nameof(EveryControl))]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    public Task TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJob(string control) =>
        TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJobAsync(new MemoryContinuationStore(), control);

    [Theory]
    [MemberData(nameof(EveryControl))]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    public Task ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBefore(string control) =>
        ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBeforeAsync(new MemoryContinuationStore(), control);

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    public Task AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeld() =>
        AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeldAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-137")]
    public Task AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBack() =>
        AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBackAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    public Task AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindow() =>
        AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindowAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-109")]
    public Task AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStart() =>
        AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStartAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-109")]
    public Task AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStart() =>
        AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStartAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-112")]
    public Task ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimit() =>
        ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimitAsync(new MemoryContinuationStore());
}
