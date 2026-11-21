using Bellhop.Jobs;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>Seeds many enqueued PlainJobs in one statement, for tests that need more jobs than creating each would allow in their time.</summary>
internal static class ThrottledJobs
{
    /// <summary>
    /// Inserts <paramref name="count"/> enqueued PlainJobs into the default queue with the keys given, as creates would
    /// store them but without their Created transitions.
    /// </summary>
    public static async Task InsertAsync(TestDatabase db, int count, string? concurrencyKey = null, string? rateLimitKey = null, int maxAttempts = 5)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts,
                retry_delay_ticks, timeout_ticks, concurrency_key, rate_limit_key)
            SELECT 'PlainJob', 'default', 0, {(int)JobState.Enqueued}, '{"{}"}', now(), now(), nextval('bellhop.enqueue_order'), @max_attempts,
                ARRAY[]::bigint[], {TimeSpan.FromMinutes(5).Ticks}, @concurrency_key, @rate_limit_key
            FROM generate_series(1, @count)
            """,
            connection);
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("max_attempts", maxAttempts);
        command.Parameters.Add(new NpgsqlParameter("concurrency_key", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)concurrencyKey ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("rate_limit_key", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)rateLimitKey ?? DBNull.Value });
        (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).Should().Be(count);
    }
}
