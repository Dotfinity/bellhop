using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Performance;

/// <summary>
/// The claim's and the completion's cost per job does not grow with the backlog: with 60,000 jobs enqueued over several
/// queues and priorities, a claim and a completion through the store do as many logical reads as with 2,000. The reads
/// are the server's own count for each statement the store ran in the test's database, from its plan cache, which the
/// test clears for that database before the measured calls, compared statement by statement.
/// </summary>
public sealed class ClaimCostTests(SqlServerServer server)
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 60_000;
    private const int _calls = 20;

    // Each seek or row lookup descends its B-tree, and between the two backlogs the jobs table and its larger indexes
    // can gain a level: one read more per descent. No statement of a claim or a completion descends more than a few
    // trees, so 5 reads a call per statement covers it, far below what a read of the backlog adds (hundreds of pages of
    // the first queue's jobs).
    private const double _slack = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-7")]
    [Trait("Req", "TECH-40")]
    public async Task ClaimingAndCompletingAJob_With60000JobsEnqueued_DoesAsManyLogicalReadsAsWith2000()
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
        large.Keys.Should().BeEquivalentTo(small.Keys, "both sizes measure the same statements of a claim and a completion:{0}{1}", Environment.NewLine, report);
        small.Keys.Should().Contain(s => s.Contains("UPDLOCK, READPAST", StringComparison.Ordinal), "the claim's pick is measured:{0}{1}", Environment.NewLine, report)
            .And.Contain(s => s.Contains("SET state = 2", StringComparison.Ordinal), "the claim's update is measured:{0}{1}", Environment.NewLine, report);
        var grown = small.Keys
            .Where(s => large[s].Reads / (double)large[s].Executions > (small[s].Reads / (double)small[s].Executions) + _slack)
            .ToList();
        grown.Should().BeEmpty("a claim and a completion seek the same few entries whatever the backlog:{0}{1}", Environment.NewLine, report);
    }

    /// <summary>
    /// Seeds a database with <paramref name="backlog"/> enqueued jobs over three queues and three priorities, claims and
    /// completes a few through the store, clears the database's plan cache, then claims and completes
    /// <see cref="_calls"/> more. Each statement the store ran at least once a call since the clear, with its executions
    /// and logical reads.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, (long Executions, long Reads)>> MeasureAsync(int backlog)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            WITH n AS (SELECT TOP ({backlog}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT N'PlainJob', N'q' + CAST(1 + g % 3 AS nvarchar(10)), (g / 3 % 3) * 5, {(int)JobState.Enqueued}, N'{"{}"}', SYSUTCDATETIME(), SYSUTCDATETIME(), g,
                5, N'[]', 0
            FROM n;
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, created_at, N'seed', 0 FROM bellhop.jobs;
            UPDATE STATISTICS bellhop.jobs WITH FULLSCAN;
            UPDATE STATISTICS bellhop.job_transitions WITH FULLSCAN;
            """));

        var claim = new JobClaim("node-a", ["q1", "q2", "q3"], ["PlainJob"], TimeSpan.FromMinutes(5));
        await ClaimAndCompleteAsync(store, claim, 5);
        await db.ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        await ClaimAndCompleteAsync(store, claim, _calls);

        // Only statements run once a call or more: a one-off, such as an automatic update of statistics, is no cost per job.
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

    private static async Task ClaimAndCompleteAsync(SqlServerJobStore store, JobClaim claim, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var claimed = await store.ClaimJobAsync(claim, Ct);
            claimed.Should().NotBeNull();
            (await store.EndRunAsync(claimed!.Job.Id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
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
