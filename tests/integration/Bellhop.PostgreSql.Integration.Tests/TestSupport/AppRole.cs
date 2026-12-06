using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A login role for an application on one test database, with nothing on the database but <c>CONNECT</c>: PUBLIC's
/// default <c>CONNECT</c> and <c>TEMPORARY</c> are revoked, and <c>CREATE</c> is granted only when asked for. Roles
/// are server-wide, so disposing drops the role and what it owns; dispose it before the database.
/// </summary>
public sealed class AppRole : IAsyncDisposable
{
    private readonly TestDatabase _database;

    private AppRole(TestDatabase database, string name, string connectionString)
    {
        _database = database;
        Name = name;
        ConnectionString = connectionString;
    }

    public string Name { get; }

    /// <summary>The database's connection string, signed in as this role.</summary>
    public string ConnectionString { get; }

    public static async Task<AppRole> CreateAsync(TestDatabase database, bool mayCreateSchemas = false)
    {
        var name = $"bellhop_app_{Guid.NewGuid():N}";
        await database.ExecuteAsync(
            $"""
            CREATE ROLE {name} LOGIN PASSWORD '{SecretScan.CanaryPassword}';
            REVOKE ALL ON DATABASE {database.Name} FROM PUBLIC;
            GRANT CONNECT ON DATABASE {database.Name} TO {name};
            """);
        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Username = name,
            Password = SecretScan.CanaryPassword,
            Pooling = false,
        }.ConnectionString;
        var role = new AppRole(database, name, connectionString);
        if (mayCreateSchemas)
        {
            await role.ThenAsync(() => database.ExecuteAsync($"GRANT CREATE ON DATABASE {database.Name} TO {name}"));
        }

        return role;
    }

    /// <summary>Runs a step of the role's setup, dropping the role when it fails so no role outlives the test.</summary>
    public async Task ThenAsync(Func<Task> step)
    {
        try
        {
            await step();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs SQL in a session of this role's own, as a DBA signed in as it would.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync() =>
        await _database.CleanUpAsync($"DROP OWNED BY {Name}; DROP ROLE {Name}");
}
