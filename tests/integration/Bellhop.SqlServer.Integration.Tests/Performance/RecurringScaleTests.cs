using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Bellhop.Scheduling;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.SqlServer.Tests.Performance;

/// <summary>
/// The due recurring jobs among 20,000 definitions in one store, next due one second apart from an hour after the
/// seeding: the store finds them with one statement per poll, whose actual plan seeks the filtered NextRunAt index
/// <c>recurring_jobs_next_run</c> as a range, whether none or some are due, and never scans the table.
/// </summary>
public sealed class RecurringScaleTests(SqlServerServer server)
{
    private const int _definitions = 20_000;
    private const int _due = 100;
    private const string _template = "tenant-00000/report";

    private static readonly StoreSql _sql = new("bellhop");

    // Spread over the whole table, so the due rows are not all on the first pages.
    private static readonly string[] _dueNames =
        [.. Enumerable.Range(0, _due).Select(i => string.Create(CultureInfo.InvariantCulture, $"tenant-{i * (_definitions / 4 / _due):D5}/report"))];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task TheDueQuery_SeeksTheNextRunIndexAsARange_WhetherNoneOrSomeAreDue()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, store);

        var none = await ActualPlanAsync(db);
        await MakeDueAsync(db);
        var some = await ActualPlanAsync(db);

        foreach (var (plan, rows) in new[] { (none, 0), (some, _due) })
        {
            Report($"{rows} due:\n{Describe(plan)}");
            var seek = plan.Descendants(Showplan("RelOp"))
                .Where(r => (string?)r.Attribute("PhysicalOp") == "Index Seek")
                .Should().ContainSingle(r => IndexOf(r) == "[recurring_jobs_next_run]", "the due rows are read by a seek of the NextRunAt index").Subject;
            seek.Descendants(Showplan("SeekPredicateNew")).Concat(seek.Descendants(Showplan("SeekPredicate")))
                .Should().NotBeEmpty("the seek is a range on next_run_at");
            ActualRows(seek).Should().Be(rows, "the range holds the due rows only");
            plan.Descendants(Showplan("RelOp"))
                .Where(r => (string?)r.Attribute("PhysicalOp") is "Clustered Index Scan" or "Table Scan" or "Index Scan")
                .Should().BeEmpty("no part of the table is scanned");
        }
    }

    [Fact]
    [Trait("Req", "NFR-14")]
    public async Task APoll_ReadsTheDueJobsWithOneRequest()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var seeding = await db.CreateMigratedStoreAsync())
        {
            await SeedAsync(db, seeding);
        }

        await MakeDueAsync(db);
        var connectionString = new SqlConnectionStringBuilder(db.ConnectionString) { ApplicationName = $"bellhop-poll-{Guid.NewGuid():N}" }.ConnectionString;
        await using var store = new SqlServerJobStore(connectionString, new SqlServerStoreOptions(), NullLoggerFactory.Instance);
        await store.GetUtcNowAsync(Ct);
        await using var recording = await RequestRecording.StartAsync(server.ConnectionString, connectionString);

        var due = await store.GetDueRecurringJobsAsync(RecurringTrigger.BatchSize, Ct);

        due.Should().HaveCount(_due);
        (await recording.ReadAsync()).Should().ContainSingle("one poll is one statement")
            .Which.Statement.Should().Contain("recurring_jobs");
    }

    /// <summary>
    /// Stores one runtime recurring job through the store and clones it in SQL to <see cref="_definitions"/> with names of
    /// four jobs per tenant, each next due a second after the one before, from an hour on, so none is due until the test
    /// makes some due.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db, SqlServerJobStore store)
    {
        var now = await db.NowAsync();
        (await store.AddRecurringJobAsync(
            new RecurringJobRecord
            {
                Name = _template,
                Origin = RecurringJobOrigin.Runtime,
                State = RecurringJobState.Active,
                JobName = "PlainJob",
                Schedule = "0 * * * *",
                NextRunAt = now.AddHours(1),
            },
            Ct)).Should().BeTrue();

        await db.ExecuteAsync(
            $"""
            WITH digits AS (SELECT d FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(d)),
            numbers AS (
                SELECT a.d + 10 * b.d + 100 * c.d + 1000 * e.d + 10000 * f.d AS g
                FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits e CROSS JOIN digits f)
            INSERT INTO bellhop.recurring_jobs (name, origin, state, state_before_orphan, job_name, schedule, time_mode, time_zone,
                misfire_policy, overlap_policy, orphan_policy, allow_runtime_override, payload, definition_hash, next_run_at,
                version, max_queued_occurrences, max_run_all_occurrences, active_from, active_until, namespace)
            SELECT CONCAT(N'tenant-', FORMAT(n.g / 4, 'D5'), N'/', CHOOSE(n.g % 4 + 1, N'report', N'sync', N'digest', N'cleanup')),
                t.origin, t.state, t.state_before_orphan, t.job_name, t.schedule, t.time_mode, t.time_zone, t.misfire_policy,
                t.overlap_policy, t.orphan_policy, t.allow_runtime_override, t.payload, t.definition_hash,
                DATEADD(second, 3600 + n.g, SYSUTCDATETIME()), NEXT VALUE FOR bellhop.recurring_versions,
                t.max_queued_occurrences, t.max_run_all_occurrences, t.active_from, t.active_until, t.namespace
            FROM bellhop.recurring_jobs AS t CROSS JOIN numbers AS n
            WHERE t.name = N'{_template}' AND n.g BETWEEN 1 AND {_definitions - 1};
            UPDATE STATISTICS bellhop.recurring_jobs WITH FULLSCAN;
            """);
        (await db.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM bellhop.recurring_jobs WHERE state = {(int)RecurringJobState.Active} AND next_run_at > SYSUTCDATETIME()"))
            .Should().Be(_definitions, "every definition is Active and none is due yet");
    }

    private static Task MakeDueAsync(TestDatabase db) =>
        db.ExecuteAsync($"UPDATE bellhop.recurring_jobs SET next_run_at = DATEADD(second, -30, SYSUTCDATETIME()) WHERE name IN ({string.Join(", ", _dueNames.Select(n => $"N'{n}'"))})");

    /// <summary>
    /// The actual plan of the store's due query, run as the store runs it: parameterized, with the trigger's batch size and
    /// the default namespace.
    /// </summary>
    private static async Task<XDocument> ActualPlanAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        await using (var statistics = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await statistics.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new SqlCommand(_sql.GetDueRecurringJobs, connection);
        command.Parameters.Add(new SqlParameter("@max_count", SqlDbType.Int) { Value = RecurringTrigger.BatchSize });
        command.Parameters.Add(new SqlParameter("@namespace", SqlDbType.NVarChar, StoreNamespace.MaxLength) { Value = StoreNamespace.Default });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
        }

        (await reader.NextResultAsync(Ct)).Should().BeTrue("STATISTICS XML returns the plan after the rows");
        (await reader.ReadAsync(Ct)).Should().BeTrue();
        return XDocument.Parse(reader.GetString(0));
    }

    private static XName Showplan(string name) => XName.Get(name, "http://schemas.microsoft.com/sqlserver/2004/07/showplan");

    private static string? IndexOf(XElement relOp) =>
        (string?)relOp.Elements().SelectMany(e => e.Elements(Showplan("Object"))).FirstOrDefault()?.Attribute("Index");

    private static long ActualRows(XElement relOp) =>
        relOp.Element(Showplan("RunTimeInformation"))!.Elements(Showplan("RunTimeCountersPerThread"))
            .Sum(c => long.Parse((string)c.Attribute("ActualRows")!, CultureInfo.InvariantCulture));

    private static string Describe(XDocument plan) =>
        string.Join('\n', plan.Descendants(Showplan("RelOp")).Select(r =>
            $"  {r.Attribute("PhysicalOp")?.Value} {IndexOf(r)} rows={(r.Element(Showplan("RunTimeInformation")) is null ? "?" : ActualRows(r).ToString(CultureInfo.InvariantCulture))}"));

    private static void Report(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}
