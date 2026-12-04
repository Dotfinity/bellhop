using System.Text.RegularExpressions;
using Bellhop.Storage;
using SQLitePCL;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// The transaction an <see cref="InventoryCase"/> is measured in, rolled back after it, on a connection of the test's own
/// with foreign keys on, as the store's connections have them: for the statements the case runs first to find its
/// parameters, as the store runs them before the statement measured, and for the statement itself, prepared, bound and
/// stepped through SQLite's own interface so its counters can be read.
/// </summary>
internal sealed partial class InventoryScope
{
    private readonly sqlite3 _handle;

    public InventoryScope(sqlite3 handle, DateTimeOffset anchor)
    {
        _handle = handle;
        Anchor = anchor;
    }

    /// <summary>The time the seed's data is placed around, the store's clock in every case.</summary>
    public DateTimeOffset Anchor { get; }

    /// <summary>Runs <paramref name="statement"/> and reads the first column of its rows.</summary>
    public Task<IReadOnlyList<T>> ColumnAsync<T>(InventoryStatement statement)
    {
        var rows = new List<T>();
        Run(statement, stmt => rows.Add(Read<T>(stmt)));
        return Task.FromResult<IReadOnlyList<T>>(rows);
    }

    public Task ExecuteAsync(InventoryStatement statement)
    {
        Run(statement, _ => { });
        return Task.CompletedTask;
    }

    /// <summary>
    /// The plan SQLite gives <paramref name="statement"/> with its values bound, then the statement run to its end: the
    /// steps of SQLite's virtual machine, the steps of full scans, the pages fetched, the rows it returned and the rows it wrote.
    /// </summary>
    public MeasuredStatement Measure(InventoryStatement statement)
    {
        var plan = new List<PlanStep>();
        Run(statement with { Sql = "EXPLAIN QUERY PLAN " + statement.Sql }, stmt => plan.Add(new PlanStep(
            raw.sqlite3_column_int(stmt, 0), raw.sqlite3_column_int(stmt, 1), raw.sqlite3_column_text(stmt, 3).utf8_to_string())));

        var pagesBefore = Pages();
        var rows = 0;
        long steps = 0, fullScanSteps = 0, autoIndexes = 0, written = 0;
        Run(statement, _ => rows++, stmt =>
        {
            steps = raw.sqlite3_stmt_status(stmt, raw.SQLITE_STMTSTATUS_VM_STEP, 0);
            fullScanSteps = raw.sqlite3_stmt_status(stmt, raw.SQLITE_STMTSTATUS_FULLSCAN_STEP, 0);
            autoIndexes = raw.sqlite3_stmt_status(stmt, raw.SQLITE_STMTSTATUS_AUTOINDEX, 0);

            // The connection keeps the count of its last write, so a read would answer a stale one.
            written = raw.sqlite3_stmt_readonly(stmt) == 0 ? raw.sqlite3_changes(_handle) : 0;
        });
        return new MeasuredStatement(plan, Tables(statement.Sql), steps, fullScanSteps, autoIndexes, Pages() - pagesBefore, rows, written);
    }

    /// <summary>
    /// The store's tables <paramref name="sql"/> reads, under the name each is read by in a plan: its alias, or its own
    /// name where it has none.
    /// </summary>
    private static Dictionary<string, string> Tables(string sql)
    {
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in TableReference().Matches(sql))
        {
            var table = match.Groups["table"].Value;
            tables[match.Groups["alias"].Success ? match.Groups["alias"].Value : table] = table;
        }

        return tables;
    }

    // Every page fetched on the connection, from the cache or not.
    private long Pages()
    {
        raw.sqlite3_db_status(_handle, raw.SQLITE_DBSTATUS_CACHE_HIT, out var hits, out _, 0).Should().Be(raw.SQLITE_OK);
        raw.sqlite3_db_status(_handle, raw.SQLITE_DBSTATUS_CACHE_MISS, out var misses, out _, 0).Should().Be(raw.SQLITE_OK);
        return (long)hits + misses;
    }

    private void Run(InventoryStatement statement, Action<sqlite3_stmt> row, Action<sqlite3_stmt>? done = null)
    {
        raw.sqlite3_prepare_v2(_handle, statement.Sql, out var stmt, out var tail).Should().Be(
            raw.SQLITE_OK, "{0}: {1}", raw.sqlite3_errmsg(_handle).utf8_to_string(), statement.Sql);
        tail.Trim().Should().BeEmpty("one statement is run at a time");
        using (stmt)
        {
            for (var i = 1; i <= raw.sqlite3_bind_parameter_count(stmt); i++)
            {
                var name = raw.sqlite3_bind_parameter_name(stmt, i).utf8_to_string()[1..];
                (statement.Parameters.ContainsKey(name) || name == "namespace").Should().BeTrue(
                    "a case gives every parameter its statement names, null on purpose included: @{0} in {1}", name, statement.Sql);
                var value = statement.Parameters.TryGetValue(name, out var given) ? given : StoreNamespace.Default;
                Bind(stmt, i, value).Should().Be(raw.SQLITE_OK);
            }

            int result;
            while ((result = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                row(stmt);
            }

            result.Should().Be(raw.SQLITE_DONE, "{0}: {1}", raw.sqlite3_errmsg(_handle).utf8_to_string(), statement.Sql);
            done?.Invoke(stmt);
        }
    }

    private static int Bind(sqlite3_stmt stmt, int index, object? value) => value switch
    {
        null => raw.sqlite3_bind_null(stmt, index),
        string text => raw.sqlite3_bind_text(stmt, index, text),
        int number => raw.sqlite3_bind_int64(stmt, index, number),
        long number => raw.sqlite3_bind_int64(stmt, index, number),
        bool flag => raw.sqlite3_bind_int64(stmt, index, flag ? 1 : 0),
        double real => raw.sqlite3_bind_double(stmt, index, real),
        _ => throw new ArgumentException($"No binding for a {value.GetType()}.", nameof(value)),
    };

    private static T Read<T>(sqlite3_stmt stmt) => typeof(T) == typeof(string)
        ? (T)(object)raw.sqlite3_column_text(stmt, 0).utf8_to_string()
        : (T)(object)raw.sqlite3_column_int64(stmt, 0);

    // A quoted table of the store, then its alias where the statement gives one; an INDEXED BY may come between.
    [GeneratedRegex("\"(?<table>bellhop_[a-z_]+)\"(?:\\s+INDEXED\\s+BY\\s+\"[a-z_]+\")?(?:\\s+AS\\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*))?")]
    private static partial Regex TableReference();
}
