using System.Data;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// The transaction an <see cref="InventoryCase"/> is measured in, rolled back after it, for the commands the case runs
/// first to find its parameters, as the store runs them before the command measured.
/// </summary>
internal sealed class InventoryScope(SqlConnection connection, SqlTransaction transaction, DateTimeOffset anchor)
{
    /// <summary>The time the seed's data is placed around; the database's clock was there when the seed began.</summary>
    public DateTimeOffset Anchor => anchor;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="statement"/> and reads the rows of its first result with <paramref name="read"/>.</summary>
    public async Task<IReadOnlyList<T>> ReadAsync<T>(InventoryStatement statement, Func<SqlDataReader, T> read)
    {
        await using var command = Command(connection, transaction, statement);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    /// <summary>Runs <paramref name="statement"/> and reads the first column of its first result's rows.</summary>
    public Task<IReadOnlyList<T>> ColumnAsync<T>(InventoryStatement statement) => ReadAsync(statement, static reader => reader.GetFieldValue<T>(0));

    /// <summary>Runs <paramref name="statement"/>, a write.</summary>
    public async Task ExecuteAsync(InventoryStatement statement)
    {
        await using var command = Command(connection, transaction, statement);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>
    /// A command of <paramref name="statement"/> on the connection, with the store's default namespace as
    /// <c>@namespace</c> unless the statement gives one, as the store gives every command.
    /// </summary>
    public static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, InventoryStatement statement)
    {
        var command = new SqlCommand(statement.Sql, connection, transaction) { CommandTimeout = 300 };
        statement.Parameters(command.Parameters);
        if (!command.Parameters.Contains("@namespace"))
        {
            command.Parameters.Add(new SqlParameter("@namespace", SqlDbType.NVarChar, Bellhop.Storage.StoreNamespace.MaxLength) { Value = Bellhop.Storage.StoreNamespace.Default });
        }

        return command;
    }
}
