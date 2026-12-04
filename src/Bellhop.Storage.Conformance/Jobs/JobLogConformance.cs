using static Bellhop.Storage.Conformance.Checks.JobLogStoreChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// A job's captured log and progress: lines kept in order up to the limit, writes only from the run that holds the job,
/// and removal with the job.
/// </summary>
public abstract class JobLogConformance : StoreConformance
{
    /// <summary>Appended lines are read back with every field in the order written, a new log is empty, and an unknown id reads null.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public Task AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNull() =>
        ContinuationCheckAsync(AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNullAsync);

    /// <summary>Under KeepFirst, lines past the limit are dropped and the log is marked, and once marked it stores nothing more, from any attempt.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public Task KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttempt() =>
        ContinuationCheckAsync(KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttemptAsync);

    /// <summary>The limit counts the lines of every attempt, and a requeue keeps the log and the progress.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-126")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgress() =>
        ContinuationCheckAsync(TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgressAsync);

    /// <summary>
    /// Eight writers append to one held job at once, under a limit: the log never passes the limit, and each writer's lines
    /// keep their order.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public Task SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_AndEachWritersLinesKeepTheirOrder() =>
        ContinuationCheckAsync(SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_AndEachWritersLinesKeepTheirOrderAsync);

    /// <summary>Append and progress from a run that does not hold the job answer not held, and change nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothing() =>
        ContinuationCheckAsync(AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothingAsync);

    /// <summary>SetJobProgress stores the fraction, message, attempt and the store's time, each report replacing the last, and refuses invalid values.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValues() =>
        ContinuationCheckAsync(SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValuesAsync);

    /// <summary>An append with an invalid line is refused without quoting it, and stores no line of it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public Task AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfIt() =>
        ContinuationCheckAsync(AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfItAsync);

    /// <summary>Delete, retention and batch removal take the job's log and progress with it, and a bystander keeps its own.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-119")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwn() =>
        ContinuationCheckAsync(DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwnAsync);
}
