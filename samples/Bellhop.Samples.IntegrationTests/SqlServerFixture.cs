using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Bellhop.Samples.IntegrationTests;

/// <summary>
/// A SQL Server in Docker, started once for the test class that uses it and removed after it, with a database for the
/// tests: the container's own connection string is on master, where an application keeps no tables.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private const string _database = "orders";

    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();

    /// <summary>The connection string of the tests' database.</summary>
    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _container.StartAsync(ct);

        var master = _container.GetConnectionString();
        await using (var connection = new SqlConnection(master))
        {
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand($"CREATE DATABASE [{_database}]", connection);
            await command.ExecuteNonQueryAsync(ct);
        }

        ConnectionString = new SqlConnectionStringBuilder(master) { InitialCatalog = _database }.ConnectionString;
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
