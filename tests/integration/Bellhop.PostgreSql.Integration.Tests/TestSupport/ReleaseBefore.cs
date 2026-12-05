using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Statements shaped as the release before namespaces sends them, for nodes of that release on a schema it did not
/// migrate: none names the namespace column, so its writes take the column's default and its reads and claims see every
/// namespace's rows.
/// </summary>
internal static class ReleaseBefore
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Applies the migrations up to <paramref name="version"/>, as the release before left the schema.</summary>
    public static async Task MigrateToAsync(TestDatabase db, int version)
    {
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= version))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }
    }

    /// <summary>The heartbeat upsert of the release before, word for word: it never writes the namespace.</summary>
    public static async Task HeartbeatAsync(TestDatabase db, string node, params string[] names)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO bellhop.nodes (node, names, recurring_jobs, last_heartbeat_at)
            VALUES (@node, @names, jsonb_object(@recurring_keys, @recurring_values), now())
            ON CONFLICT (node) DO UPDATE
            SET names = excluded.names, recurring_jobs = excluded.recurring_jobs, last_heartbeat_at = excluded.last_heartbeat_at
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("node", NpgsqlDbType.Text) { Value = node });
        command.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names });
        command.Parameters.Add(new NpgsqlParameter("recurring_keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = Array.Empty<string>() });
        command.Parameters.Add(new NpgsqlParameter("recurring_values", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = Array.Empty<string>() });
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>An enqueued job inserted with the columns the release before writes; its id's number.</summary>
    public static async Task<long> InsertJobAsync(TestDatabase db, string name, string queue, string? uniqueKey = null)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            FormattableString.Invariant(
                $$"""
                INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts,
                    retry_delay_ticks, timeout_ticks, unique_key, long_running)
                VALUES (@name, @queue, 0, {{(int)JobState.Enqueued}}, '{}', now(), now(), nextval('bellhop.enqueue_order'), 5,
                    ARRAY[]::bigint[], 0, @unique_key, false)
                RETURNING id
                """),
            connection);
        command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = name });
        command.Parameters.Add(new NpgsqlParameter("queue", NpgsqlDbType.Text) { Value = queue });
        command.Parameters.Add(new NpgsqlParameter("unique_key", NpgsqlDbType.Text) { Value = (object?)uniqueKey ?? DBNull.Value });
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>
    /// The claim of the release before: the store's claim of jobs without throttle keys with its namespace condition
    /// taken out, which is the statement that release sends. The job's id number it claimed, or null.
    /// </summary>
    public static async Task<long?> ClaimAsync(TestDatabase db, string node, string queue, string name)
    {
        var current = new StoreSql("bellhop").ClaimUnthrottledJob;
        var claim = current.Replace("j.namespace = @namespace AND ", string.Empty, StringComparison.Ordinal);
        claim.Should().NotBe(current, "the claim's namespace condition is the one the release before lacks")
            .And.NotContain("namespace", "the release before names no namespace");
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(claim, connection);
        command.Parameters.Add(new NpgsqlParameter("queues", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = new[] { queue } });
        command.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = new[] { name } });
        command.Parameters.Add(new NpgsqlParameter("node", NpgsqlDbType.Text) { Value = node });
        command.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.Interval) { Value = TimeSpan.FromMinutes(1) });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue("the claim always returns one row");
        var id = reader.GetOrdinal("id");
        return reader.IsDBNull(id) ? null : reader.GetInt64(id);
    }
}
