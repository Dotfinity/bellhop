using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using static Bellhop.Storage.Conformance.Checks.LastOutcomeStoreChecks;

namespace Bellhop.Storage.Conformance.Recurring;

/// <summary>
/// A recurring job's last outcome: recorded in the same write as what caused it, an occurrence's job that ends by whichever
/// call or an occurrence that is skipped, and changed by nothing else.
/// </summary>
/// <remarks>
/// The checks need a store that keeps occurrences. Every test is virtual, so a store whose engine legitimately differs overrides one with its own expectation: see
/// <see cref="StoreConformance"/>.
/// </remarks>
public abstract class LastOutcomeConformance : StoreConformance
{
    /// <summary>Every way an occurrence's job can end records its outcome, with the occurrence, the job and the time of that end.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    [InlineData("succeeds", RecurringJobOutcomeKind.Succeeded)]
    [InlineData("fails for the last time", RecurringJobOutcomeKind.DeadLettered)]
    [InlineData("times out with no attempt left", RecurringJobOutcomeKind.DeadLettered)]
    [InlineData("loses its lease with no attempt left", RecurringJobOutcomeKind.DeadLettered)]
    [InlineData("is cancelled while enqueued", RecurringJobOutcomeKind.Cancelled)]
    [InlineData("is cancelled while failed", RecurringJobOutcomeKind.Cancelled)]
    [InlineData("is cancelled while processing", RecurringJobOutcomeKind.Cancelled)]
    [InlineData("loses its lease while its cancellation is requested", RecurringJobOutcomeKind.Cancelled)]
    [InlineData("is cancelled by a later occurrence under CancelPrevious", RecurringJobOutcomeKind.Cancelled)]
    [InlineData("is superseded by a later occurrence", RecurringJobOutcomeKind.Cancelled)]
    public virtual Task AnOccurrencesJobThatEnds_RecordsItsOutcome_WithTheOccurrenceAndJob_InTheWriteThatEndsIt(string ending, RecurringJobOutcomeKind kind) =>
        CheckAsync(s => AnOccurrencesJobThatEnds_RecordsItsOutcome_WithTheOccurrenceAndJob_InTheWriteThatEndsItAsync(s, ending, kind));

    /// <summary>An occurrence skipped by its overlap policy records the skip with its reason.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    [InlineData(OverlapPolicy.Skip, RecurringOccurrenceSkipReason.Overlap)]
    [InlineData(OverlapPolicy.Queue, RecurringOccurrenceSkipReason.QueueFull)]
    public virtual Task AnOccurrenceSkippedByItsOverlapPolicy_RecordsTheSkip_WithItsReason(OverlapPolicy policy, RecurringOccurrenceSkipReason reason) =>
        CheckAsync(s => AnOccurrenceSkippedByItsOverlapPolicy_RecordsTheSkip_WithItsReasonAsync(s, policy, reason));

    /// <summary>A job that is enqueued, runs, waits for its retry or becomes Unroutable leaves the last outcome as it was.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    [InlineData(JobState.Processing)]
    [InlineData(JobState.Failed)]
    [InlineData(JobState.Unroutable)]
    [InlineData(JobState.Enqueued)]
    public virtual Task AJobThatRunsFailsAndWaitsForItsRetryOrBecomesUnroutable_LeavesTheLastOutcomeAsItWas(JobState state) =>
        CheckAsync(s => AJobThatRunsFailsAndWaitsForItsRetryOrBecomesUnroutable_LeavesTheLastOutcomeAsItWasAsync(s, state));

    /// <summary>A later outcome replaces the earlier one.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    public virtual Task ALaterOutcome_ReplacesTheEarlierOne() =>
        CheckAsync(ALaterOutcome_ReplacesTheEarlierOneAsync);

    /// <summary>Under Allow the last outcome is the one recorded last, also when an earlier occurrence's job ends after a later one's.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    public virtual Task UnderAllow_TheLastOutcome_IsTheOneRecordedLast_EvenWhenAnEarlierOccurrencesJobEndsAfterALaterOnes() =>
        CheckAsync(UnderAllow_TheLastOutcome_IsTheOneRecordedLast_EvenWhenAnEarlierOccurrencesJobEndsAfterALaterOnesAsync);

    /// <summary>A requeued job leaves the outcome until it ends again, then records the new one.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public virtual Task ARequeuedJob_LeavesTheOutcomeUntilItEndsAgain_ThenRecordsTheNewOne(JobState ended) =>
        CheckAsync(s => ARequeuedJob_LeavesTheOutcomeUntilItEndsAgain_ThenRecordsTheNewOneAsync(s, ended));

    /// <summary>Deleting the job keeps the outcome it recorded.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    public virtual Task ADeletedJob_KeepsTheOutcomeItRecorded() =>
        CheckAsync(ADeletedJob_KeepsTheOutcomeItRecordedAsync);

    /// <summary>The last outcome belongs to the name, so it outlives the recurring job's removal and is read for a new job of the name.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    public virtual Task TheLastOutcome_BelongsToTheName_SoItOutlivesARemovalAndANewJobOfTheName() =>
        CheckAsync(TheLastOutcome_BelongsToTheName_SoItOutlivesARemovalAndANewJobOfTheNameAsync);

    /// <summary>A job that no occurrence enqueued records no outcome, also in a queue named after the recurring job.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    public virtual Task AJobThatNoOccurrenceEnqueued_RecordsNoOutcome_EvenInAQueueNamedAfterTheRecurringJob() =>
        CheckAsync(AJobThatNoOccurrenceEnqueued_RecordsNoOutcome_EvenInAQueueNamedAfterTheRecurringJobAsync);

    /// <summary>A name with no outcome reads null, and the read refuses a null list and a cancelled token.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "TECH-31")]
    public virtual Task ANameWithNoOutcome_ReadsNull_AndTheReadChecksItsArguments() =>
        CheckAsync(ANameWithNoOutcome_ReadsNull_AndTheReadChecksItsArgumentsAsync);

    // The time is frozen before the check reads Store, as FreezeTimeAsync may give a different one.
    private Task CheckAsync(Func<RecurringStore, Task> check) =>
        StoreCheckAsync(async s =>
        {
            await s.FreezeTimeAsync(Ct);
            await check(new RecurringStore(s));
        });
}
