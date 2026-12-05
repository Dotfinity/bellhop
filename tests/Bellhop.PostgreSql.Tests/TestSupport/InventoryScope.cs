using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The transaction an <see cref="InventoryCase"/> is measured in, rolled back after it, for the statements the case runs
/// first to find its parameters, as the store runs them before the statement measured.
/// </summary>
internal sealed class InventoryScope(NpgsqlConnection connection, NpgsqlTransaction transaction, DateTimeOffset anchor)
{
    /// <summary>The time the seed's data is placed around; the database's clock was there when the seed began.</summary>
    public DateTimeOffset Anchor => anchor;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="statement"/> and reads its rows with <paramref name="read"/>.</summary>
    public async Task<IReadOnlyList<T>> ReadAsync<T>(InventoryStatement statement, Func<NpgsqlDataReader, T> read)
    {
        await using var command = Command(statement);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    /// <summary>Runs <paramref name="statement"/> and reads the first column of its rows.</summary>
    public Task<IReadOnlyList<T>> ColumnAsync<T>(InventoryStatement statement) => ReadAsync(statement, static reader => reader.GetFieldValue<T>(0));

    public async Task ExecuteAsync(InventoryStatement statement)
    {
        await using var command = Command(statement);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private NpgsqlCommand Command(InventoryStatement statement)
    {
        var command = new NpgsqlCommand(statement.Sql, connection, transaction);
        statement.Parameters(command.Parameters);
        if (!command.Parameters.Contains("namespace"))
        {
            command.Parameters.AddWithValue("namespace", NpgsqlTypes.NpgsqlDbType.Text, Bellhop.Storage.StoreNamespace.Default);
        }

        return command;
    }
}
