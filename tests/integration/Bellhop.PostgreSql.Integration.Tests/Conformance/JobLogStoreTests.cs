using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps a job's captured log and progress: it runs the conformance suite's
/// <see cref="JobLogConformance"/>, each test on a database of its own. The case after it checks what the suite cannot
/// see: the stored lines of concurrent writers are numbered from 1 without a gap, and the job's log size is theirs.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class JobLogStoreTests(PostgresServer server) : JobLogConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Fact]
    [Trait("Req", "INV-126")]
    [Trait("Req", "TECH-31")]
    public async Task ConcurrentWriters_NumberTheStoredLinesFromOneWithoutAGap_AndTheJobsLogSizeIsTheirSizes()
    {
        const int MaxWriters = 8;
        const int MaxAppends = 10;

        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceContinuationStore(postgres);
        var (id, claim) = await s.ProcessingAsync();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var writers = Enumerable.Range(0, MaxWriters).Select(w => Task.Run(
            async () =>
            {
                await start.Task;
                for (var n = 0; n < MaxAppends; n++)
                {
                    var lines = new[] { JobLogStoreChecks.Line($"writer {w} line {2 * n}"), JobLogStoreChecks.Line($"writer {w} line {(2 * n) + 1}") };
                    (await s.Store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = lines, Limit = 1_000_000 }, Ct))
                        .Should().Be(JobLogAppendOutcome.Appended);
                }
            },
            Ct)).ToList();
        start.SetResult();
        await Task.WhenAll(writers);

        var number = PostgresJobs.Number(id);
        (await postgres.Db.ScalarAsync<int[]>($"SELECT array_agg(line_no ORDER BY line_no) FROM bellhop.job_log_lines WHERE job_id = {number}"))
            .Should().Equal(Enumerable.Range(1, MaxWriters * MaxAppends * 2), "the lines are numbered from 1 in the order they were stored, without a gap");
        (await postgres.Db.ScalarAsync<long>($"SELECT sum(size) FROM bellhop.job_log_lines WHERE job_id = {number}"))
            .Should().Be(await postgres.Db.ScalarAsync<long>($"SELECT log_size FROM bellhop.jobs WHERE id = {number}"), "the job's log size is its lines' sizes");
    }
}
