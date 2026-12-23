using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using SQLitePCL;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// The claim's and the completion's cost per job does not grow with the backlog: with 60,000 jobs enqueued over several
/// queues and priorities, a claim and a completion through the store fetch as many pages as with 2,000, and the claim's
/// pick of its candidate runs as many steps of SQLite's virtual machine.
/// </summary>
public sealed class ClaimCostTests
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 60_000;
    private const int _calls = 20;
    private const string _queues = """["q1","q2","q3"]""";
    private const string _names = """["PlainJob"]""";

    // Each lookup of a row or an index entry descends its B-tree, and between the two backlogs the jobs table and its
    // larger indexes gain a level: one page more per descent. A claim descends about a dozen trees and a completion a
    // few, so 20 pages covers it, far below what a read of the backlog adds (over a thousand pages for a claim that
    // sorts its first queue).
    private const double _pageSlack = 20;

    // Steps of SQLite's virtual machine do not count B-tree levels, so a seek runs as many at both sizes; a read of the
    // backlog adds millions.
    private const double _stepSlack = 10;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-7")]
    [Trait("Req", "TECH-42")]
    public async Task ClaimingAndCompletingAJob_With60000JobsEnqueued_CostsAsMuchAsWith2000()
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
                grown.Add(string.Create(CultureInfo.InvariantCulture, $"{measure}: {before} at {_smallBacklog} enqueued jobs, {after} at {_largeBacklog}"));
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        string.Join(Environment.NewLine, grown).Should().BeEmpty("a claim and a completion seek the same few entries whatever the backlog:{0}{1}", Environment.NewLine, report);
    }

    /// <summary>
    /// Seeds a database with <paramref name="backlog"/> enqueued jobs over three queues and three priorities; then claims
    /// and completes <see cref="_calls"/> of them through the store, counting the pages each call fetches, and runs the
    /// claim's statements on a connection of the test's own, counting their steps. Each measure, by name.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, double>> MeasureAsync(int backlog)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {backlog})
            INSERT INTO bellhop_jobs (namespace, name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT '{StoreNamespace.Default}', 'PlainJob', 'q' || (1 + n % 3), (n / 3 % 3) * 5, {(int)JobState.Enqueued}, '{"{}"}', 0, 0, n, 5, '[]', 0 FROM g;
            INSERT INTO bellhop_job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, created_at, 'seed', 0 FROM bellhop_jobs;
            """));

        var measures = new Dictionary<string, double>(StringComparer.Ordinal);
        var pages = await SqlitePageReads.AttachAsync(db.ConnectionString, connections: 2);
        var claim = new JobClaim("node-a", ["q1", "q2", "q3"], ["PlainJob"], TimeSpan.FromMinutes(5));
        long claimPages = 0, completionPages = 0;
        for (var i = 0; i < _calls; i++)
        {
            var before = pages.Fetched;
            var claimed = await store.ClaimJobAsync(claim, Ct);
            var claimedAt = pages.Fetched;
            claimed.Should().NotBeNull();
            (await store.EndRunAsync(claimed!.Job.Id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            (claimPages, completionPages) = (claimPages + claimedAt - before, completionPages + pages.Fetched - claimedAt);
        }

        claimPages.Should().BePositive("the store claims on the counted connections");
        completionPages.Should().BePositive("the store completes on the counted connections");
        measures["pages per claim"] = (double)claimPages / _calls;
        measures["pages per completion"] = (double)completionPages / _calls;

        var sql = new SqliteStoreSql("bellhop");
        measures["ClaimCandidate steps"] = await StepsAsync(db, sql.ClaimCandidate, expectsJob: true);
        measures["HasClaimableJob steps"] = await StepsAsync(db, sql.HasClaimableJob, expectsJob: false);
        return measures;
    }

    /// <summary>
    /// The steps SQLite's virtual machine runs for the first row of <paramref name="statement"/>, bound as the store binds
    /// it for the claim, on a connection of the test's own.
    /// </summary>
    private static async Task<double> StepsAsync(SqliteTestDatabase db, string statement, bool expectsJob)
    {
        await using var connection = await db.OpenAsync();
        raw.sqlite3_prepare_v2(connection.Handle, statement, out var prepared).Should().Be(raw.SQLITE_OK, raw.sqlite3_errmsg(connection.Handle).utf8_to_string());
        using (prepared)
        {
            Bind("@queues", _queues);
            Bind("@names", _names);
            Bind("@namespace", StoreNamespace.Default);
            Bind("@node", "node-a");
            raw.sqlite3_step(prepared).Should().Be(raw.SQLITE_ROW);
            if (expectsJob)
            {
                raw.sqlite3_column_type(prepared, 0).Should().Be(raw.SQLITE_INTEGER, "the statement picks a waiting job");
            }

            return raw.sqlite3_stmt_status(prepared, raw.SQLITE_STMTSTATUS_VM_STEP, 0);
        }

        void Bind(string name, string value)
        {
            var index = raw.sqlite3_bind_parameter_index(prepared, name);
            if (index > 0)
            {
                raw.sqlite3_bind_text(prepared, index, value).Should().Be(raw.SQLITE_OK);
            }
        }
    }
}
