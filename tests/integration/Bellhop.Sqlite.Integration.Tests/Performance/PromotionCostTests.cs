using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.Sqlite.Storage;
using Microsoft.Extensions.Time.Testing;
using SQLitePCL;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// A promotion pass of a namespace with nothing scheduled costs the same whatever another namespace has scheduled further
/// ahead: with 60,000 of namespace b's jobs and retries due hours later, a pass of namespace a fetches
/// as many pages as with 2,000, and its reads of the due jobs and of the next due time run as many steps of SQLite's
/// virtual machine. The indexes of due times are shared by every namespace, so only the look-ahead's end keeps the next
/// due read from walking b's entries.
/// </summary>
public sealed class PromotionCostTests
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 60_000;
    private const int _calls = 20;

    // A pass descends the two indexes of due times twice and reads the store's state; between the two backlogs those
    // indexes and the jobs table can gain a level, one page more per descent. 20 pages covers that, far below what a read
    // of b's entries adds (a lookup of the jobs table for each of tens of thousands of them).
    private const double _pageSlack = 20;

    // Steps of SQLite's virtual machine do not count B-tree levels, so a bounded seek runs as many at both sizes; a walk of
    // b's entries adds several for each of them.
    private const double _stepSlack = 10;

    private static readonly DateTimeOffset _now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan _lookAhead = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-10")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-42")]
    public async Task APromotionPass_NextToAnotherNamespaces60000FutureJobs_CostsAsMuchAsNextTo2000()
    {
        var small = await MeasureAsync(_smallBacklog);
        var large = await MeasureAsync(_largeBacklog);

        var report = new StringBuilder();
        var grown = new List<string>();
        foreach (var (measure, before) in small)
        {
            var after = large[measure];
            var slack = measure.EndsWith("steps", StringComparison.Ordinal) ? _stepSlack : _pageSlack;
            report.AppendLine(CultureInfo.InvariantCulture, $"{measure}: {before} at {_smallBacklog}, {after} at {_largeBacklog}");
            if (after > before + slack)
            {
                grown.Add(string.Create(CultureInfo.InvariantCulture, $"{measure}: {before} at {_smallBacklog} future jobs of b, {after} at {_largeBacklog}"));
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        string.Join(Environment.NewLine, grown).Should().BeEmpty("a pass of a reads no entry of b's whatever b holds:{0}{1}", Environment.NewLine, report);
    }

    /// <summary>
    /// Seeds a database with <paramref name="backlog"/> jobs of namespace b, one in ten waiting for a retry, the rest
    /// scheduled, all due an hour or more ahead, and none of namespace a. Then promotes <see cref="_calls"/> times in a through the store, counting the pages each pass fetches, and runs the
    /// pass's two reads on a connection of the test's own, counting their steps. Each measure, by name.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, double>> MeasureAsync(int backlog)
    {
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(_now);
        var store = db.CreateStore(clock: clock, namespaceName: "a");
        await store.MigrateAsync(Ct);
        var hour = TimeSpan.FromHours(1).Ticks;
        var step = TimeSpan.FromMilliseconds(100).Ticks;
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {backlog})
            INSERT INTO bellhop_jobs (namespace, name, queue, priority, state, payload, created_at, scheduled_at, retry_at, attempt, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT 'b', 'PlainJob', 'default', 0,
                CASE WHEN n % 10 = 0 THEN {(int)JobState.Failed} ELSE {(int)JobState.Scheduled} END, '{"{}"}', {_now.UtcTicks},
                CASE WHEN n % 10 = 0 THEN NULL ELSE {_now.UtcTicks + hour} + n * {step} END,
                CASE WHEN n % 10 = 0 THEN {_now.UtcTicks + hour} + n * {step} ELSE NULL END,
                CASE WHEN n % 10 = 0 THEN 1 ELSE 0 END, 5, '[]', 0
            FROM g;
            """));

        var b = (await db.CreateStore(clock: clock, namespaceName: "b").PromoteDueJobsAsync(1, TimeSpan.FromHours(2), "node-b", Ct)).NextDueIn;
        b.Should().Be(TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(100), "b's jobs are in the store, the first an hour and a step ahead");

        var measures = new Dictionary<string, double>(StringComparer.Ordinal);
        var pages = await SqlitePageReads.AttachAsync(db.ConnectionString, connections: 2);
        var before = pages.Fetched;
        for (var i = 0; i < _calls; i++)
        {
            var promotion = await store.PromoteDueJobsAsync(1000, _lookAhead, "node-a", Ct);
            (promotion.Promoted.Count, promotion.NextDueIn).Should().Be((0, (TimeSpan?)null), "a has no job");
        }

        var fetched = pages.Fetched - before;
        fetched.Should().BePositive("the store promotes on the counted connections");
        measures["pages per pass"] = (double)fetched / _calls;

        var sql = new SqliteStoreSql("bellhop");
        measures["GetDueJobs steps"] = await StepsAsync(db, sql.GetDueJobs);
        measures["GetNextDueTimes steps"] = await StepsAsync(db, sql.GetNextDueTimes);
        return measures;
    }

    /// <summary>
    /// The steps SQLite's virtual machine runs for every row of <paramref name="statement"/>, bound as the store binds it
    /// for a pass of namespace a at <see cref="_now"/>, on a connection of the test's own.
    /// </summary>
    private static async Task<double> StepsAsync(SqliteTestDatabase db, string statement)
    {
        await using var connection = await db.OpenAsync();
        raw.sqlite3_prepare_v2(connection.Handle, statement, out var prepared).Should().Be(raw.SQLITE_OK, raw.sqlite3_errmsg(connection.Handle).utf8_to_string());
        using (prepared)
        {
            Bind("@now", _now.UtcTicks);
            Bind("@until", (_now + _lookAhead).UtcTicks);
            Bind("@max_count", 1000);
            var index = raw.sqlite3_bind_parameter_index(prepared, "@namespace");
            index.Should().BePositive("the statement reads one namespace");
            raw.sqlite3_bind_text(prepared, index, "a").Should().Be(raw.SQLITE_OK);

            int result;
            do
            {
                result = raw.sqlite3_step(prepared);
            }
            while (result == raw.SQLITE_ROW);

            result.Should().Be(raw.SQLITE_DONE);
            return raw.sqlite3_stmt_status(prepared, raw.SQLITE_STMTSTATUS_VM_STEP, 0);
        }

        void Bind(string name, long value)
        {
            var index = raw.sqlite3_bind_parameter_index(prepared, name);
            if (index > 0)
            {
                raw.sqlite3_bind_int64(prepared, index, value).Should().Be(raw.SQLITE_OK);
            }
        }
    }
}
