using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Tests.TestSupport;
using static Bellhop.Storage.Conformance.Checks.JobLogStoreChecks;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store keeps a job's captured log and progress as the in-memory store does, each check on a database of
/// its own: the checks are shared, see <see cref="JobLogStoreChecks"/>. Concurrent writers are also checked to number the
/// stored lines from 1 without a gap.
/// </summary>
public sealed class JobLogStoreTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public Task AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNull() =>
        RunAsync(AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNullAsync);

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public Task KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttempt() =>
        RunAsync(KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttemptAsync);

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgress() =>
        RunAsync(TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgressAsync);

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public Task SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_KeepEachWritersOrder_AndNumberTheLinesWithoutAGap() =>
        RunAsync(async s =>
        {
            var id = await SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_AndEachWritersLinesKeepTheirOrderAsync(s);

            var db = ((PostgresContinuationStore)s).Db;
            var number = PostgresJobs.Number(id);
            (await db.ScalarAsync<int[]>($"SELECT array_agg(line_no ORDER BY line_no) FROM bellhop.job_log_lines WHERE job_id = {number}"))
                .Should().Equal(Enumerable.Range(1, 100), "the lines are numbered from 1 in the order they were stored, without a gap");
            (await db.ScalarAsync<long>($"SELECT sum(size) FROM bellhop.job_log_lines WHERE job_id = {number}"))
                .Should().Be(await db.ScalarAsync<long>($"SELECT log_size FROM bellhop.jobs WHERE id = {number}"), "the job's log size is its lines' sizes");
        });

    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothing() =>
        RunAsync(AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothingAsync);

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValues() =>
        RunAsync(SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValuesAsync);

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public Task AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfIt() =>
        RunAsync(AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfItAsync);

    [Fact]
    [Trait("Req", "INV-119")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public Task DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwn() =>
        RunAsync(DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwnAsync);

    private async Task RunAsync(Func<ContinuationStore, Task> check)
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await check(s);
    }
}
