using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage.Conformance;
using Npgsql;

namespace AcceptanceConformance.Postgres;

/// <summary>
/// A database of its own for one test, on the server whose connection string the acceptance test sets in
/// <see cref="ServerVariable"/>, dropped when the test's store is disposed.
/// </summary>
internal sealed class ConformanceDatabase : IAsyncDisposable
{
    public const string ServerVariable = "BELLHOP_CONFORMANCE_POSTGRES";

    private static readonly Lazy<string> Server = new(() =>
        Environment.GetEnvironmentVariable(ServerVariable) is { Length: > 0 } server
            ? server
            : throw new InvalidOperationException($"Set {ServerVariable} to the connection string of a user that may create databases."));

    private readonly string _name;

    private ConformanceDatabase(string name) => _name = name;

    /// <summary>The PostgreSQL store on a new database, with the schema migrated.</summary>
    public static async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct)
    {
        var name = $"conformance_{Guid.NewGuid():N}";
        await ExecuteAsync($"CREATE DATABASE {name} TEMPLATE template0", ct);
        var connectionString = new NpgsqlConnectionStringBuilder(Server.Value) { Database = name }.ConnectionString;
        return await PostgresConformanceStore.CreateAsync(connectionString, new ConformanceDatabase(name), null, ct);
    }

    public async ValueTask DisposeAsync() => await ExecuteAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)", CancellationToken.None);

    private static async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Server.Value);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
