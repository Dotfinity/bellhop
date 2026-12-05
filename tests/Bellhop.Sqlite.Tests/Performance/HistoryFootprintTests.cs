using System.Text.RegularExpressions;
using Bellhop.Sqlite.Storage;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// What a node's polls cost it on a SQLite file with a long job history: each poll's read goes through a partial index
/// of the jobs in its active state, so finished jobs are never read into the node, however many are stored.
/// </summary>
/// <remarks>
/// SQLite runs in the node's process, so its page cache is node memory too; the store leaves it at SQLite's default,
/// a bounded size per connection, whatever the file holds. Index use by cleanup and dashboard queries is not checked
/// here.
/// </remarks>
public sealed partial class HistoryFootprintTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> PollStatements => new()
    {
        { nameof(SqliteStoreSql.HasClaimableJob), "bellhop_jobs_enqueued" },
        { nameof(SqliteStoreSql.ClaimCandidate), "bellhop_jobs_enqueued" },
        { nameof(SqliteStoreSql.GetDueJobs), "bellhop_jobs_scheduled" },
        { nameof(SqliteStoreSql.GetDueJobs), "bellhop_jobs_failed" },
        { nameof(SqliteStoreSql.GetExpiredLeases), "bellhop_jobs_processing" },
        { nameof(SqliteStoreSql.GetStaleJobs), "bellhop_jobs_enqueued_at" },
        { nameof(SqliteStoreSql.GetUnroutableJobs), "bellhop_jobs_unroutable" },
        { nameof(SqliteStoreSql.GetSchedulingLag), "bellhop_jobs_enqueued_at" },
        { nameof(SqliteStoreSql.GetQueueDepths), "bellhop_jobs_enqueued" },
    };

    [Theory]
    [Trait("Req", "NFR-13")]
    [MemberData(nameof(PollStatements))]
    public async Task APollsRead_GoesThroughAPartialIndexOfActiveJobs_AndNeverScansTheJobsTable(string statement, string index)
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);

        var plan = await QueryPlan.ExplainAsync(db, StatementOf(statement));

        plan.Should().Contain(step => step.Contains($" INDEX {index}", StringComparison.Ordinal), "{0} reads the jobs it needs through {1}", statement, index);
        plan.Should().NotContain(step => FullJobsScan().IsMatch(step), "a scan of the jobs table would read the whole history");
    }

    private static string StatementOf(string name)
    {
        var sql = new SqliteStoreSql("bellhop");
        return name switch
        {
            nameof(SqliteStoreSql.HasClaimableJob) => sql.HasClaimableJob,
            nameof(SqliteStoreSql.ClaimCandidate) => sql.ClaimCandidate,
            nameof(SqliteStoreSql.GetDueJobs) => sql.GetDueJobs,
            nameof(SqliteStoreSql.GetExpiredLeases) => sql.GetExpiredLeases,
            nameof(SqliteStoreSql.GetStaleJobs) => sql.GetStaleJobs,
            nameof(SqliteStoreSql.GetUnroutableJobs) => sql.GetUnroutableJobs,
            nameof(SqliteStoreSql.GetSchedulingLag) => sql.GetSchedulingLag,
            nameof(SqliteStoreSql.GetQueueDepths) => sql.GetQueueDepths,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No such poll statement."),
        };
    }

    // A step that reads the jobs table row by row without an index, under its name or the aliases the statements give it.
    [GeneratedRegex("^SCAN (bellhop_jobs|j|w|p)$")]
    private static partial Regex FullJobsScan();
}
