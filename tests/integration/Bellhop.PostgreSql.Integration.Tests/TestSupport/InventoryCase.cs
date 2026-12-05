using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// One statement of the cleanup or dashboard inventory, as the store runs it for one read or write: <see cref="Prepare"/>
/// runs what the store runs before it in the same transaction, such as the lock that picks the ids a removal is given,
/// and answers the statement with its parameters.
/// </summary>
/// <param name="Name">What the statement is for, as the test reports it.</param>
/// <param name="Prepare">Finds the statement's parameters in the case's transaction.</param>
internal sealed record InventoryCase(string Name, Func<InventoryScope, Task<InventoryStatement>> Prepare)
{
    /// <summary>
    /// Why the statement's reads follow the data it reads and may grow with the store, when they do; null when a later
    /// store of twice as many jobs must not make it read more than half as much again.
    /// </summary>
    public string? Grows { get; init; }

    /// <summary>
    /// The most rows the statement may read, at either size: about half as many again as it was measured to read, and 50
    /// at least, so a plan that reads past what it returns fails though it reads no more with twice the jobs; null for a
    /// statement that <see cref="Grows"/>.
    /// </summary>
    public double? MaxRows { get; init; }

    /// <summary>
    /// The tables the statement reads whole by design, each a table of settings or of one row, which do not grow with the
    /// jobs; a scan of any other table fails the case.
    /// </summary>
    public IReadOnlyList<string> WholeTables { get; init; } = [];

    /// <summary>
    /// The fewest rows the statement returns, or writes when it returns none, on the seed at either size: a page fills, a
    /// backlog fills its batch, a lookup finds its row. 0 for a case that finds nothing by design, such as nothing
    /// expired, which must then find nothing. A statement that finds nothing reads little, so without this a parameter
    /// bound to the wrong value would pass as a cheap plan.
    /// </summary>
    public int? Returns { get; init; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Runs the case on <paramref name="db"/> under <c>EXPLAIN (ANALYZE, BUFFERS)</c> in a transaction that is then rolled
    /// back, counting the sequential scans the transaction makes while the statement runs.
    /// </summary>
    public async Task<MeasuredPlan> MeasureAsync(TestDatabase db, DateTimeOffset anchor)
    {
        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var statement = await Prepare(new InventoryScope(connection, transaction, anchor));
        var before = await SequentialScansAsync(connection, transaction);
        var plan = await QueryPlan.ExplainAsync(connection, statement.Sql, "ANALYZE, BUFFERS", statement.Parameters, transaction);
        var after = await SequentialScansAsync(connection, transaction);
        await transaction.RollbackAsync(Ct);
        var scans = after
            .Select(table => (table.Key, Count: table.Value - before.GetValueOrDefault(table.Key)))
            .Where(table => table.Count > 0)
            .ToDictionary(table => table.Key, table => table.Count, StringComparer.Ordinal);
        return new MeasuredPlan(plan, scans);
    }

    public override string ToString() => Name;

    // The counts of the transaction so far, which the server keeps until it ends; the foreign keys' cascades included.
    private static async Task<Dictionary<string, long>> SequentialScansAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(
            "SELECT relname, seq_scan FROM pg_stat_xact_user_tables WHERE schemaname = 'bellhop'", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var scans = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync(Ct))
        {
            scans[reader.GetString(0)] = reader.GetInt64(1);
        }

        return scans;
    }
}
