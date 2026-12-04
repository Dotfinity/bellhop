using SQLitePCL;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// One statement of the cleanup or dashboard inventory, as the store runs it for one read or write: <see cref="Prepare"/>
/// runs what the store runs before it in the same transaction, such as the read that picks the ids a removal is given,
/// and answers the statement with its values.
/// </summary>
/// <param name="Name">What the statement is for, as the test reports it.</param>
/// <param name="Prepare">Finds the statement's values in the case's transaction.</param>
internal sealed record InventoryCase(string Name, Func<InventoryScope, Task<InventoryStatement>> Prepare)
{
    /// <summary>
    /// Why the statement's reads follow the data it reads and may grow with the store, when they do; null when a store
    /// of twice as many jobs must not make it run more than half as many steps again.
    /// </summary>
    public string? Grows { get; init; }

    /// <summary>
    /// The most VM steps the statement may run, at either size: about half as many again as it was measured to run, and
    /// 200 at least, so a plan that reads past what it returns fails though it reads no more with twice the jobs; null for
    /// a statement that <see cref="Grows"/>.
    /// </summary>
    public double? MaxSteps { get; init; }

    /// <summary>
    /// The tables the statement reads whole by design, each a table of settings or of one row, which do not grow with the
    /// jobs; a scan of any other table fails the case.
    /// </summary>
    public IReadOnlyList<string> WholeTables { get; init; } = [];

    /// <summary>
    /// The tables whose rows the statement walks in rowid order from the newest under its LIMIT, which SQLite shows as a
    /// scan: allowed only with <see cref="MaxSteps"/>, so the walk is shown to stop after about a page.
    /// </summary>
    public IReadOnlyList<string> NewestFirst { get; init; } = [];

    /// <summary>
    /// The fewest rows the statement returns, or writes when it returns none, on the seed at either size: a page fills, a
    /// backlog fills its batch, a lookup finds its row. 0 for a case that finds nothing by design, such as nothing
    /// expired, which must then find nothing. A statement that finds nothing runs few steps, so without this a value
    /// bound wrong would pass as a cheap plan.
    /// </summary>
    public int? Returns { get; init; }

    /// <summary>
    /// Runs the case on <paramref name="db"/> in a transaction that is then rolled back, on a connection of the test's own
    /// with foreign keys on, so a removal's cascades run as they do on the store's connections.
    /// </summary>
    public async Task<MeasuredStatement> MeasureAsync(SqliteTestDatabase db, DateTimeOffset anchor)
    {
        await using var connection = await db.OpenAsync();
        Exec(connection.Handle!, "PRAGMA foreign_keys = ON");
        Exec(connection.Handle!, "BEGIN");
        try
        {
            var scope = new InventoryScope(connection.Handle!, anchor);
            var statement = await Prepare(scope);
            return scope.Measure(statement);
        }
        finally
        {
            Exec(connection.Handle!, "ROLLBACK");
        }
    }

    public override string ToString() => Name;

    private static void Exec(sqlite3 handle, string sql) =>
        raw.sqlite3_exec(handle, sql).Should().Be(raw.SQLITE_OK, raw.sqlite3_errmsg(handle).utf8_to_string());
}
