using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using static Bellhop.Storage.Conformance.Checks.JobLogStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a job's captured log and progress: the checks are shared with the PostgreSQL store's tests,
/// see <see cref="JobLogStoreChecks"/>. The case after them is about how a line is counted against the limit, which
/// every store takes from the line.
/// </summary>
public sealed class JobLogStoreTests
{
    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public Task AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNull() =>
        AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNullAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public Task KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttempt() =>
        KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttemptAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "REQ-166")]
    public Task TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgress() =>
        TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgressAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-126")]
    public Task SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_AndEachWritersLinesKeepTheirOrder() =>
        SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_AndEachWritersLinesKeepTheirOrderAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public Task AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothing() =>
        AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothingAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValues() =>
        SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValuesAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-165")]
    public Task AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfIt() =>
        AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfItAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-119")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public Task DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwn() =>
        DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwnAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "INV-126")]
    public void Size_CountsTheUtf8BytesOfTheCategoryMessageExceptionAndEveryKeyAndValue_AndNothingElse()
    {
        var line = new JobLogLine
        {
            At = DateTimeOffset.MaxValue,
            Level = LogLevel.Critical,
            Category = "c",
            Message = "é",
            Properties = [new("k", "😀"), new("n", null), new("e", string.Empty)],
            Exception = "x",
            Attempt = 99,
        };
        var bare = new JobLogLine { At = DateTimeOffset.MinValue, Level = LogLevel.Trace, Category = "c", Message = string.Empty, Attempt = 1 };

        line.Size.Should().Be(1 + 2 + 1 + 4 + 1 + 1 + 1, "é is two bytes and the emoji four; a null value counts nothing; time, level and attempt count nothing");
        bare.Size.Should().Be(1);
    }
}
