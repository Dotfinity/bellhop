using static Bellhop.Storage.Conformance.Checks.ClaimRaceChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Claims under concurrency: callers on several nodes draining one queue or claiming one job at once never give a job two
/// claims, recovery on several nodes takes each expired lease back once and no lease that still lasts, and the token of a
/// claim taken back no longer moves its job.
/// </summary>
public abstract class ClaimConformance : StoreConformance
{
    /// <summary>
    /// Many claimers on several nodes drain one queue at once, round after round: every job is claimed exactly once, by the
    /// claimer the store answered, under a lease token no other claim got.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "SCN-104")]
    [Trait("Req", "TECH-31")]
    public Task ManyClaimersDrainingOneQueue_ClaimEveryJobExactlyOnce_UnderATokenOfItsOwn() =>
        StoreCheckAsync(async s =>
            await ManyClaimersDrainingOneQueue_ClaimEveryJobExactlyOnce_UnderATokenOfItsOwnAsync(await NodesAsync(s, 4), claimers: 8, jobsPerRound: 12, RaceRoundCount));

    /// <summary>
    /// Many callers on several nodes claim one enqueued job at once, by its id or from its queue, round after round: exactly
    /// one gets it, and every other claim by id answers not enqueued.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "TECH-31")]
    public Task ManyCallersClaimingOneJob_ByIdOrFromItsQueue_GiveItToExactlyOne() =>
        StoreCheckAsync(async s => await ManyCallersClaimingOneJob_ByIdOrFromItsQueue_GiveItToExactlyOneAsync(await NodesAsync(s, 4), claimers: 8, RaceRoundCount));

    /// <summary>
    /// A lease that still lasts is never taken back; once leases end, recovery on every node at once takes each job back
    /// exactly once, to enqueued below its max attempts and to dead-lettered at them, as interrupted.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "INV-104")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    public Task ExpiredLeases_AreTakenBackOnce_ByRecoveryOnManyNodesAtOnce_AndLiveOnesNever() =>
        StoreCheckAsync(async s => await ExpiredLeases_AreTakenBackOnce_ByRecoveryOnManyNodesAtOnce_AndLiveOnesNeverAsync(s, await NodesAsync(s, 4), jobsPerRound: 4, RaceRoundCount));

    /// <summary>
    /// Once recovery took a job back, its old lease token no longer renews, completes, fails or releases it, and the next
    /// claim gets a new token that does.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "TECH-31")]
    public Task OnceRecoveryTookAJobBack_TheOldTokenNoLongerRenewsCompletesFailsOrReleasesIt_ButTheNextClaimsDoes() =>
        StoreCheckAsync(OnceRecoveryTookAJobBack_TheOldTokenNoLongerRenewsCompletesFailsOrReleasesIt_ButTheNextClaimsDoesAsync);

    /// <summary>
    /// Once recovery took a job back and another node claimed it again, each end, release, progress write and renewal
    /// under the old token, on the store that made the old claim, is refused and leaves the job, its history and its
    /// result exactly as the new claim holds them; the new claim then renews and completes. Each write has a round and a
    /// job of its own.
    /// </summary>
    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "TECH-31")]
    public Task OnceAnotherNodeReclaimedAJob_EveryWriteUnderTheOldTokenIsRefused_AndLeavesTheReclaimsRecordAsItWas() =>
        StoreCheckAsync(OnceAnotherNodeReclaimedAJob_EveryWriteUnderTheOldTokenIsRefused_AndLeavesTheReclaimsRecordAsItWasAsync);

    /// <summary>
    /// A requested cancellation takes precedence over a retry, a timeout and a hand-back, in the write that ends the run,
    /// but not over a success or a permanent failure.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "TECH-31")]
    public Task ARequestedCancellation_TakesPrecedenceOverARetryATimeoutAndAHandBack_ButNotOverASuccessOrAPermanentFailure() =>
        StoreCheckAsync(ARequestedCancellation_TakesPrecedenceOverARetryATimeoutAndAHandBack_ButNotOverASuccessOrAPermanentFailureAsync);

    /// <summary>A cancellation requested while another node writes the run's retry is never lost to it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "INV-103")]
    public Task ACancellationRacingARetry_EndsTheRunOnce_AndTheJobCancelled() =>
        StoreCheckAsync(async s => await ACancellationRacingARetry_EndsTheRunOnce_AndTheJobCancelledAsync(await NodesAsync(s, 2), RaceRoundCount));
}
