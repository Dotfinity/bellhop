using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// One command of the cleanup or dashboard inventory, as the store runs it for one read or write: <see cref="Prepare"/>
/// runs what the store runs before it in the same transaction, such as the pick that finds the batches a removal is
/// given, and answers the command with its parameters. A command is a batch of statements on SQL Server; each
/// statement's plan is measured.
/// </summary>
/// <param name="Name">What the command is for, as the test reports it.</param>
/// <param name="Prepare">Finds the command's parameters in the case's transaction.</param>
internal sealed record InventoryCase(string Name, Func<InventoryScope, Task<InventoryStatement>> Prepare)
{
    /// <summary>
    /// Why the command's reads follow the data it reads and may grow with the store, when they do; null when a later
    /// store of twice as many jobs must not make it read more than half as much again.
    /// </summary>
    public string? Grows { get; init; }

    /// <summary>
    /// The most rows the command may read, at either size: about half as many again as it was measured to read, and 50 at
    /// least, so a plan that reads past what it returns fails though it reads no more with twice the jobs; null for a
    /// command that <see cref="Grows"/>.
    /// </summary>
    public double? MaxRows { get; init; }

    /// <summary>
    /// The tables the command reads whole by design, each a table of settings or of one row, which do not grow with the
    /// jobs; a scan of any other table fails the case.
    /// </summary>
    public IReadOnlyList<string> WholeTables { get; init; } = [];

    /// <summary>
    /// The tables whose index the command walks from one end in key order under a TOP, newest or oldest first, which the
    /// plan shows as a scan: bounded by <see cref="MaxRows"/>, so the walk is shown to stop after about a page, or by the
    /// reason it <see cref="Grows"/>.
    /// </summary>
    public IReadOnlyList<string> Ordered { get; init; } = [];

    /// <summary>
    /// The fewest rows the command returns in its first result, or for a write the most rows one of its operators wrote,
    /// on the seed at either size: a page fills, a backlog fills its batch, a lookup finds its row. 0 for a case that
    /// finds nothing by design, such as nothing expired, which must then find nothing. A command that finds nothing reads
    /// little, so without this a parameter given the wrong value would pass as a cheap plan.
    /// </summary>
    public int? Returns { get; init; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Runs the case on <paramref name="db"/> under <c>SET STATISTICS XML ON</c> in a transaction that is then rolled
    /// back. The database's plan cache is cleared first, so each statement is compiled for the case's own values, as the
    /// first run after a restart would compile it; or, given <paramref name="compiledFor"/>, for that case's values, run
    /// first in a transaction of its own, so the case runs with the plans that case left cached; or, without
    /// <paramref name="clearCache"/>, with whatever plans the server holds.
    /// </summary>
    public async Task<QueryPlan> MeasureAsync(TestDatabase db, DateTimeOffset anchor, InventoryCase? compiledFor = null, bool clearCache = true)
    {
        await using var connection = await db.OpenAsync();
        if (clearCache)
        {
            await ExecuteAsync(connection, null, "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        }

        if (compiledFor is not null)
        {
            await using var first = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            await RunAsync(connection, first, await compiledFor.Prepare(new InventoryScope(connection, first, anchor)));
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        var statement = await Prepare(new InventoryScope(connection, transaction, anchor));
        return await RunAsync(connection, transaction, statement);
    }

    /// <summary>
    /// Runs <paramref name="statement"/> under <c>SET STATISTICS XML ON</c> in <paramref name="transaction"/>, which the
    /// call rolls back, with no plan cleared: the plan the statement finds cached is the one measured.
    /// </summary>
    public static async Task<QueryPlan> RunAsync(SqlConnection connection, SqlTransaction transaction, InventoryStatement statement)
    {
        var plans = new List<XDocument>();
        long? rows = null;
        await ExecuteAsync(connection, transaction, "SET STATISTICS XML ON");
        try
        {
            await using var command = InventoryScope.Command(connection, transaction, statement);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            do
            {
                var showplan = reader.FieldCount == 1 && reader.GetName(0) == QueryPlan.ShowplanColumn;
                var count = 0L;
                while (await reader.ReadAsync(Ct))
                {
                    if (showplan)
                    {
                        plans.Add(XDocument.Parse(reader.GetString(0)));
                    }

                    count++;
                }

                if (!showplan && reader.FieldCount > 0)
                {
                    rows ??= count;
                }
            }
            while (await reader.NextResultAsync(Ct));
        }
        finally
        {
            await ExecuteAsync(connection, transaction, "SET STATISTICS XML OFF");
            await transaction.RollbackAsync(Ct);
        }

        return new QueryPlan(plans, rows ?? 0);
    }

    public override string ToString() => Name;

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
