using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The statements the server ran, from pg_stat_statements, counted per login role and database: a node that connects
/// as a role of its own has its load counted apart from the test's and other nodes'.
/// </summary>
internal static class StatementStatistics
{
    /// <summary>Creates the extension, or skips the test when the server does not load the library.</summary>
    public static async Task RequireAsync(TestDatabase db)
    {
        var loaded = await db.ScalarAsync<string>("SELECT current_setting('shared_preload_libraries')");
        if (!loaded.Contains("pg_stat_statements", StringComparison.Ordinal))
        {
            Assert.Skip(
                $"The server does not load pg_stat_statements (shared_preload_libraries is \"{loaded}\"), so the load cannot be counted. " +
                $"Unset {PostgresServer.ConnectionVariable} to let the suite start its own server, or add the library to the configured one.");
        }

        await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
    }

    /// <summary>Forgets what <paramref name="role"/> ran in this database so far.</summary>
    public static Task ResetAsync(TestDatabase db, string role) =>
        db.ExecuteAsync(
            $"SELECT pg_stat_statements_reset((SELECT oid FROM pg_roles WHERE rolname = '{role}'), (SELECT oid FROM pg_database WHERE datname = current_database()), 0)");

    /// <summary>Every statement <paramref name="role"/> ran in this database, with how often.</summary>
    public static async Task<IReadOnlyList<(string Query, long Calls)>> OfRoleAsync(TestDatabase db, string role)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT s.query, s.calls FROM pg_stat_statements AS s
            WHERE s.userid = (SELECT oid FROM pg_roles WHERE rolname = $1)
              AND s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
            """,
            connection);
        command.Parameters.AddWithValue(role);
        var statements = new List<(string, long)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            statements.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return statements;
    }
}
