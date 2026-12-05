using System.Text.RegularExpressions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The statements a node ran, as the server counts them with pg_stat_statements. The server counts per login role and
/// database, so each measured node connects as a login role of its own and the test's own statements are not counted.
/// </summary>
internal static partial class StatementStatistics
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Skips the test unless the server loads pg_stat_statements, and creates the extension in the database.</summary>
    public static async Task RequireAsync(TestDatabase db)
    {
        if (!await IsAvailableAsync(db))
        {
            var loaded = await db.ScalarAsync<string>("SELECT current_setting('shared_preload_libraries')");
            Assert.Skip(
                $"The server does not load pg_stat_statements (shared_preload_libraries is \"{loaded}\"), so the statements cannot be counted. " +
                $"Unset {PostgresServer.ConnectionVariable} to let the suite start its own server, or add the library to the configured one.");
        }
    }

    /// <summary>Whether the server loads pg_stat_statements; when it does, the extension is created in the database.</summary>
    public static async Task<bool> IsAvailableAsync(TestDatabase db)
    {
        var loaded = await db.ScalarAsync<string>("SELECT current_setting('shared_preload_libraries')");
        if (!loaded.Contains("pg_stat_statements", StringComparison.Ordinal))
        {
            return false;
        }

        await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
        return true;
    }

    /// <summary>
    /// Creates a login role named from <paramref name="prefix"/>, with the suite's canary as its password and only the
    /// privileges a node needs on a schema that is already migrated: to read and write its tables and use its sequences.
    /// Roles belong to the cluster and outlive the database, so the caller drops it with <see cref="DropRoleAsync"/>.
    /// </summary>
    public static async Task<string> CreateLoginRoleAsync(TestDatabase db, string prefix)
    {
        var role = $"{prefix}_{Guid.NewGuid():N}"[..24];
        await db.ExecuteAsync(
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{SecretScan.CanaryPassword}';
            GRANT CONNECT ON DATABASE {db.Name} TO {role};
            GRANT USAGE ON SCHEMA bellhop TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA bellhop TO {role};
            GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA bellhop TO {role};
            """);
        return role;
    }

    /// <summary>The database's connection string, as <paramref name="role"/>.</summary>
    public static string ConnectionStringOf(TestDatabase db, string role) =>
        new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = role, Password = SecretScan.CanaryPassword }.ConnectionString;

    /// <summary>Revokes the role's privileges and drops it, also when the test was cancelled.</summary>
    public static Task DropRoleAsync(TestDatabase db, string role) =>
        db.CleanUpAsync(
            $"""
            DO $$
            BEGIN
                IF EXISTS (SELECT FROM pg_roles WHERE rolname = '{role}') THEN
                    DROP OWNED BY {role};
                    DROP ROLE {role};
                END IF;
            END
            $$
            """);

    /// <summary>Forgets what <paramref name="role"/> ran in the database, so the next read counts from now.</summary>
    /// <returns>How many times the server had evicted entries, to pass to <see cref="ReadAsync"/>.</returns>
    public static async Task<long> ResetAsync(TestDatabase db, string role)
    {
        await db.ExecuteAsync(
            $"SELECT pg_stat_statements_reset((SELECT oid FROM pg_roles WHERE rolname = '{role}'), (SELECT oid FROM pg_database WHERE datname = current_database()), 0)");
        return await EvictionsAsync(db);
    }

    /// <summary>Every statement <paramref name="role"/> ran in the database since the last reset, with its calls and total execution time.</summary>
    /// <param name="evictionsAtReset">
    /// What <see cref="ResetAsync"/> returned; when given, the read skips the test if the server has evicted entries
    /// since, as it then may have dropped some of the role's: the counts may be short, so they prove nothing either way.
    /// The suite's own server never evicts, as each test's database forgets its entries when it is dropped
    /// (<see cref="TestDatabase.DisposeAsync"/>); a server other runs share can.
    /// </param>
    public static async Task<IReadOnlyList<(string Query, long Calls, double TotalMilliseconds)>> ReadAsync(
        TestDatabase db, string role, long? evictionsAtReset = null)
    {
        var statements = new List<(string, long, double)>();
        await using (var connection = await db.OpenAsync())
        await using (var command = new NpgsqlCommand(
            """
            SELECT s.query, s.calls, s.total_exec_time FROM pg_stat_statements AS s
            WHERE s.userid = (SELECT oid FROM pg_roles WHERE rolname = $1)
              AND s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
            """,
            connection))
        {
            command.Parameters.AddWithValue(role);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                statements.Add((reader.GetString(0), reader.GetInt64(1), reader.GetDouble(2)));
            }
        }

        if (evictionsAtReset is { } before && await EvictionsAsync(db) is var after && after != before)
        {
            Assert.Skip(
                $"pg_stat_statements evicted entries while the test counted (dealloc went from {before} to {after}), so the counts may be short. " +
                $"Another workload fills the server's pg_stat_statements.max: unset {PostgresServer.ConnectionVariable} to let the suite start its own server, or raise the setting.");
        }

        return statements;
    }

    /// <summary>The probe an idle node's claim runs, and the claim it runs when a job may wait.</summary>
    public static bool IsPoll(string query) => IsProbe(query) || IsClaim(query);

    public static bool IsProbe(string query) =>
        query.StartsWith("SELECT EXISTS (", StringComparison.Ordinal) && query.Contains("queue = ANY(", StringComparison.Ordinal);

    public static bool IsClaim(string query) => query.Contains("admitted AS", StringComparison.Ordinal);

    /// <summary>
    /// Whether the server's text of a statement is the store's <paramref name="sql"/>. The server shows parameters and
    /// constants, true and false among them, alike as <c>$n</c>, so both texts are compared with all of them blanked out.
    /// </summary>
    public static bool IsStatement(string recorded, string sql) => string.Equals(Blank(recorded), Blank(sql), StringComparison.Ordinal);

    public static string OneLine(string query)
    {
        var line = string.Join(' ', query.Split((char[])['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 140 ? line[..140] + "..." : line;
    }

    private static Task<long> EvictionsAsync(TestDatabase db) => db.ScalarAsync<long>("SELECT dealloc FROM pg_stat_statements_info");

    private static string Blank(string sql) =>
        string.Join(' ', Constant().Replace(sql, "?").Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"\$\d+|@\w+|'(?:[^']|'')*'|\b\d+(?:\.\d+)?\b|\b(?:true|false)\b")]
    private static partial Regex Constant();
}
