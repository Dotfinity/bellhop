using static Bellhop.Storage.Conformance.Checks.ClaimByIdThrottleStoreChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Claiming one given job by its id under the processing controls and throttles: the refusals and their order, the
/// concurrency keys it holds and the starts it records for rate limits.
/// </summary>
public abstract class ClaimByIdConformance : StoreConformance
{
    /// <summary>Each processing control that can hold a claim back, by name.</summary>
    public static TheoryData<string> EveryControl => new(Controls);

    /// <summary>A not enqueued job answers not enqueued, though every other refusal holds too, and nothing changes.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-134")]
    public Task ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChanges() =>
        ContinuationCheckAsync(ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChangesAsync);

    /// <summary>
    /// The job is held back by <paramref name="control"/>, its key and its rate at once, then by its key and rate, then by
    /// its rate alone: each answer names the first refusal that still holds, and none changes the job.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    [MemberData(nameof(EveryControl), MemberType = typeof(ClaimByIdConformance))]
    public Task TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJob(string control) =>
        ContinuationCheckAsync(s => TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJobAsync(s, control));

    /// <summary>A refused claim records no start, so the rate still admits what it did before.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    [MemberData(nameof(EveryControl), MemberType = typeof(ClaimByIdConformance))]
    public Task ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBefore(string control) =>
        ContinuationCheckAsync(s => ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBeforeAsync(s, control));

    /// <summary>A key with max two admits two holders of other nodes and queues either way claimed, then answers concurrency key held.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-134")]
    [Trait("Req", "INV-137")]
    public Task AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeld() =>
        ContinuationCheckAsync(AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeldAsync);

    /// <summary>A holder whose lease ran out still holds the key, until recovery takes it back.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-137")]
    public Task AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBack() =>
        ContinuationCheckAsync(AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBackAsync);

    /// <summary>A claim by id records one start, which a fixed window counts until the next window.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-134")]
    public Task AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindow() =>
        ContinuationCheckAsync(AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindowAsync);

    /// <summary>A claim by id in a sliding window is admitted again only once a whole window has passed since the start.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-109")]
    public Task AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStart() =>
        ContinuationCheckAsync(AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStartAsync);

    /// <summary>A key without a rate limit never holds a claim by id back, and records no start.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-109")]
    public Task AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStart() =>
        ContinuationCheckAsync(AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStartAsync);

    /// <summary>A long running job is claimed by id, though its node holds as many long running jobs as its workers limit.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-112")]
    public Task ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimit() =>
        ContinuationCheckAsync(ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimitAsync);
}
