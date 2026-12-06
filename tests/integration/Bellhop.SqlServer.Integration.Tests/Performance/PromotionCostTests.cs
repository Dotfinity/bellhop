using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Performance;

/// <summary>
/// A promotion pass of a namespace with nothing scheduled costs the same whatever another namespace has scheduled further
/// ahead: with 60,000 of namespace b's jobs and retries due hours later, a pass of namespace a through the store does as
/// many logical reads as with 2,000. The indexes of due times are shared by every namespace, so only the look-ahead's end
/// keeps the next due read from walking b's entries. The reads are the server's own count for each statement the store
/// ran in the test's database, from its plan cache, which the test clears for that database before the measured passes,
/// compared statement by statement.
/// </summary>
public sealed class PromotionCostTests(SqlServerServer server)
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 60_000;
    private const int _calls = 20;

    // Each seek descends its B-tree, and between the two backlogs the indexes of due times can gain a level: one read more
    // per descent. No statement of a pass descends more than a few trees, so 5 reads a call per statement covers it, far
    // below what a read of b's entries adds (a lookup of the jobs table for each of tens of thousands of them).
    private const double _slack = 5;

    private static readonly TimeSpan _lookAhead = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-10")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-40")]
    public async Task APromotionPass_NextToAnotherNamespaces60000FutureJobs_DoesAsManyLogicalReadsAsNextTo2000()
    {
        var small = await MeasureAsync(_smallBacklog);
        var large = await MeasureAsync(_largeBacklog);

        var report = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"At {_smallBacklog}:").Append(Describe(small))
            .AppendLine(CultureInfo.InvariantCulture, $"At {_largeBacklog}:").Append(Describe(large))
            .ToString();
        TestContext.Current.TestOutputHelper?.WriteLine(report);

        // A statement whose plan was recompiled or evicted during the calls drops out of the cache's counts; comparing the
        // same statements at both sizes keeps that from passing or failing the test by itself.
        large.Keys.Should().BeEquivalentTo(small.Keys, "both sizes measure the same statements of a pass:{0}{1}", Environment.NewLine, report);
        small.Keys.Should().Contain(s => s.Contains("j.scheduled_at > @now", StringComparison.Ordinal), "the next scheduled job's read is measured:{0}{1}", Environment.NewLine, report)
            .And.Contain(s => s.Contains("j.retry_at > @now", StringComparison.Ordinal), "the next retry's read is measured:{0}{1}", Environment.NewLine, report);
        var grown = small.Keys
            .Where(s => large[s].Reads / (double)large[s].Executions > (small[s].Reads / (double)small[s].Executions) + _slack)
            .ToList();
        grown.Should().BeEmpty("a pass of a reads no entry of b's whatever b holds:{0}{1}", Environment.NewLine, report);
    }

    /// <summary>
    /// Seeds a database with <paramref name="backlog"/> jobs of namespace b, one in ten waiting for a retry, the rest
    /// scheduled, all due an hour or more ahead, and none of namespace a; checks through the store that b sees them and a
    /// none, promotes a few times in a, clears the database's plan cache, then promotes <see cref="_calls"/> times more. Each
    /// statement the store ran at least once a pass since the clear, with its executions and logical reads.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, (long Executions, long Reads)>> MeasureAsync(int backlog)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var migrating = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            WITH n AS (SELECT TOP ({backlog}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO bellhop.jobs (namespace, name, queue, priority, state, payload, created_at, scheduled_at, retry_at, attempt, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT N'b', N'PlainJob', N'default', 0,
                CASE WHEN g % 10 = 0 THEN {(int)JobState.Failed} ELSE {(int)JobState.Scheduled} END, N'{"{}"}', SYSUTCDATETIME(),
                CASE WHEN g % 10 = 0 THEN NULL ELSE DATEADD(millisecond, 100 * g, DATEADD(hour, 1, SYSUTCDATETIME())) END,
                CASE WHEN g % 10 = 0 THEN DATEADD(millisecond, 100 * g, DATEADD(hour, 1, SYSUTCDATETIME())) END,
                CASE WHEN g % 10 = 0 THEN 1 ELSE 0 END, 5, N'[]', 0
            FROM n;
            UPDATE STATISTICS bellhop.jobs WITH FULLSCAN;
            """));

        await using var b = db.CreateStore(namespaceName: "b");
        (await b.PromoteDueJobsAsync(1, TimeSpan.FromHours(2), "node-b", Ct)).NextDueIn
            .Should().BeGreaterThan(TimeSpan.FromMinutes(59)).And.BeLessThanOrEqualTo(TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(100), "b's jobs are in the store");

        await using var a = db.CreateStore(namespaceName: "a");
        await PromoteAsync(a, 5);
        await db.ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        await PromoteAsync(a, _calls);

        // Only statements run once a pass or more: a one-off, such as an automatic update of statistics, is no cost per pass.
        await using var connection = await db.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT qs.execution_count, qs.total_logical_reads,
                LEFT(REPLACE(REPLACE(SUBSTRING(t.text, qs.statement_start_offset / 2 + 1,
                    (CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2 + 1),
                    CHAR(10), ' '), CHAR(13), ' '), 200)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = 'dbid' AND CAST(pa.value AS int) = DB_ID() AND qs.execution_count >= @calls
            ORDER BY qs.total_logical_reads DESC
            """,
            connection);
        command.Parameters.AddWithValue("@calls", _calls);
        var statements = new Dictionary<string, (long Executions, long Reads)>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var (executions, reads) = statements.GetValueOrDefault(reader.GetString(2));
            statements[reader.GetString(2)] = (executions + reader.GetInt64(0), reads + reader.GetInt64(1));
        }

        statements.Should().NotBeEmpty("the store's statements are in the plan cache of the test's database");
        return statements;
    }

    private static async Task PromoteAsync(SqlServerJobStore store, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var promotion = await store.PromoteDueJobsAsync(1000, _lookAhead, "node-a", Ct);
            (promotion.Promoted.Count, promotion.NextDueIn).Should().Be((0, (TimeSpan?)null), "a has no job");
        }
    }

    private static string Describe(IReadOnlyDictionary<string, (long Executions, long Reads)> statements)
    {
        var text = new StringBuilder();
        foreach (var (statement, (executions, reads)) in statements.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {reads} reads in {executions} executions: {statement}");
        }

        return text.ToString();
    }
}
