using System.Reflection;
using System.Text.RegularExpressions;
using Bellhop.Sqlite.Schema;
using Bellhop.Sqlite.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using SQLitePCL;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// The indexes migration 5 adds for retention and the dashboard change the plan of no other statement of the store: with
/// each statement's plan taken on the migrated schema and again with those indexes dropped, only the statements that
/// read through them by design plan differently. SQLite plans without statistics, and an index it may use for a
/// statement it can prefer to the one the statement was written for; the dashboard's indexes of jobs are partial on a
/// term only the dashboard's statements name for that reason, so the claim, promotion, lease recovery and every other
/// poll keep their own partial indexes. Every statement of <see cref="SqliteStoreSql"/>, of the alerts store and of its
/// rule evaluator is compared.
/// </summary>
public sealed partial class QueryIndexIsolationTests
{
    /// <summary>Migration 5 (0005-query-indexes.sql) as the store renders it.</summary>
    private static readonly string _queryIndexScript = EmbeddedMigrations.All.Single(static m => m.Version == 5).Render("bellhop");

    /// <summary>The indexes migration 5 creates, read from its script.</summary>
    private static readonly string[] _queryIndexes =
        [.. CreatedIndex().Matches(_queryIndexScript).Select(static m => m.Groups["name"].Value)];

    /// <summary>The statements written to read through those indexes: retention's walk of expired jobs and the dashboard's reads.</summary>
    private static readonly string[] _readThroughQueryIndexes =
    [
        nameof(SqliteStoreSql.GetExpiredJobs),
        nameof(SqliteStoreSql.GetRecentCounts),
        nameof(SqliteStoreSql.GetStateCounts),
        nameof(SqliteStoreSql.GetSeenNodePage),
        nameof(SqliteStoreSql.GetLatestHeartbeat),
        nameof(SqliteStoreSql.GetRecurringJobPage),
        nameof(SqliteStoreSql.GetApiKeyPage),
        nameof(SqliteStoreSql.ExpireApiKeys),
    ];

    private static readonly string[] _statementWords = ["SELECT", "INSERT", "UPDATE", "DELETE", "WITH"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-13")]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-42")]
    public async Task OnlyRetentionsWalkAndTheDashboardsReads_ArePlannedWithTheQueryIndexes()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        _queryIndexes.Should().NotBeEmpty().And.HaveCount(_queryIndexScript.Split("CREATE INDEX").Length - 1, "every index migration 5 creates is compared");
        var statements = Statements();

        var withIndexes = await PlansAsync(db, statements);
        await db.ExecuteAsync(string.Concat(_queryIndexes.Select(index => $"DROP INDEX \"{index}\";")));
        var withoutIndexes = await PlansAsync(db, statements);

        var changed = statements.Keys.Where(name => !withIndexes[name].SequenceEqual(withoutIndexes[name])).Order(StringComparer.Ordinal).ToList();
        foreach (var name in changed)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{name}:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", withIndexes[name])}{Environment.NewLine}without the query indexes:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", withoutIndexes[name])}");
        }

        statements.Should().HaveCountGreaterThan(150, "every statement of the store is compared");
        changed.Should().BeEquivalentTo(_readThroughQueryIndexes, "no other statement may be planned with an index added for retention or the dashboard");
        var others = statements.Keys.Except(_readThroughQueryIndexes)
            .Where(name => withIndexes[name].Any(step => _queryIndexes.Any(index => step.Contains($"INDEX {index} ", StringComparison.Ordinal) || step.EndsWith($"INDEX {index}", StringComparison.Ordinal))))
            .ToList();
        others.Should().BeEmpty("no other statement reads a query index");
    }

    /// <summary>Every statement of the store, its alerts store and their rule evaluator, by the name of the member that holds it.</summary>
    private static Dictionary<string, string> Statements()
    {
        var sql = new SqliteStoreSql("bellhop");
        var statements = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in typeof(SqliteStoreSql).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string)))
        {
            Add(property.Name, (string)property.GetValue(sql)!);
        }

        using var store = new SqliteJobStore("Data Source=unused.db", new SqliteStoreOptions(), TimeProvider.System, NullLoggerFactory.Instance);
        var alerts = new SqliteAlertsStore(store, sql, "bellhop", NullLogger.Instance);
        AddFields(alerts);
        AddFields(typeof(SqliteAlertsStore).GetField("_evaluator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(alerts)!);
        return statements;

        void AddFields(object holder)
        {
            foreach (var field in holder.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Where(f => f.FieldType == typeof(string)))
            {
                Add(holder.GetType().Name + "." + field.Name, (string)field.GetValue(holder)!);
            }
        }

        void Add(string name, string text)
        {
            var start = text.TrimStart();
            if (_statementWords.Any(word => start.StartsWith(word, StringComparison.Ordinal)))
            {
                statements.Add(name, text);
            }
        }
    }

    /// <summary>The plan of each statement, every statement of a text that holds several in turn, each step's detail.</summary>
    private static async Task<Dictionary<string, IReadOnlyList<string>>> PlansAsync(SqliteTestDatabase db, Dictionary<string, string> statements)
    {
        await using var connection = await db.OpenAsync();
        var handle = connection.Handle!;
        var plans = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (name, text) in statements)
        {
            var steps = new List<string>();
            var remaining = text;
            while (!string.IsNullOrWhiteSpace(remaining))
            {
                raw.sqlite3_prepare_v2(handle, remaining, out var one, out var tail).Should().Be(
                    raw.SQLITE_OK, "{0}: {1}", name, raw.sqlite3_errmsg(handle).utf8_to_string());
                string statement;
                using (one)
                {
                    statement = raw.sqlite3_sql(one).utf8_to_string();
                }

                raw.sqlite3_prepare_v2(handle, "EXPLAIN QUERY PLAN " + statement, out var plan).Should().Be(raw.SQLITE_OK, name);
                using (plan)
                {
                    while (raw.sqlite3_step(plan) == raw.SQLITE_ROW)
                    {
                        steps.Add(raw.sqlite3_column_text(plan, 3).utf8_to_string());
                    }
                }

                remaining = tail;
            }

            plans.Add(name, steps);
        }

        return plans;
    }

    [GeneratedRegex("CREATE INDEX IF NOT EXISTS \"(?<name>[a-z_]+)\"")]
    private static partial Regex CreatedIndex();
}
