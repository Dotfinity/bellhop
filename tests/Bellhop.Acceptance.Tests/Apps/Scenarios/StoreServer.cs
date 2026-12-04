using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;
using StackExchange.Redis;

namespace AcceptanceScenarios;

/// <summary>
/// The store's server as the application reaches it with the store's own client library, on the node's connection
/// string: its version, and a transaction of the application's own on its database.
/// </summary>
public sealed class StoreServer(IConfiguration configuration)
{
    /// <summary>The store's kind, as Scenario:Store names it.</summary>
    public string Store => configuration["Scenario:Store"] ?? "";

    private string ConnectionString => configuration.GetConnectionString("Bellhop") ?? "";

    /// <summary>The version the server reports; none for the in-memory store.</summary>
    public async Task<string> VersionAsync(CancellationToken ct)
    {
        switch (Store)
        {
            case "Postgres":
                await using (var connection = new NpgsqlConnection(ConnectionString))
                {
                    return await ScalarAsync(connection, "SELECT version()", ct);
                }

            case "SqlServer":
                await using (var connection = new SqlConnection(ConnectionString))
                {
                    return await ScalarAsync(connection, "SELECT @@VERSION", ct);
                }

            case "Sqlite":
                await using (var connection = new SqliteConnection(ConnectionString))
                {
                    return "SQLite " + await ScalarAsync(connection, "SELECT sqlite_version()", ct);
                }

            case "Redis":
                var options = ConfigurationOptions.Parse(ConnectionString);
                // INFO is an admin command to StackExchange.Redis, on this connection of the app's own alone.
                options.AllowAdmin = true;
                await using (var redis = await ConnectionMultiplexer.ConnectAsync(options))
                {
                    var info = await redis.GetServers()[0].InfoAsync("server");
                    return string.Join(", ", info.SelectMany(g => g)
                        .Where(p => p.Key is "redis_version" or "valkey_version" or "server_name" or "redis_mode")
                        .Select(p => $"{p.Key}={p.Value}"));
                }

            default:
                return "none (in-process store)";
        }
    }

    /// <summary>
    /// A connection, not yet open, to the store's own database for the SQL stores; for the others, which cannot take part
    /// in a transaction, to an in-memory SQLite database, as an application of theirs might still hold one.
    /// </summary>
    public DbConnection Connection() => Store switch
    {
        "Postgres" => new NpgsqlConnection(ConnectionString),
        "SqlServer" => new SqlConnection(ConnectionString),
        "Sqlite" => new SqliteConnection(ConnectionString),
        _ => new SqliteConnection("Data Source=:memory:"),
    };

    private static async Task<string> ScalarAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }
}
