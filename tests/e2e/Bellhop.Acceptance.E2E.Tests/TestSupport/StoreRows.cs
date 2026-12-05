using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// Reads what the nodes stored, straight from the bellhop schema's tables, so a check does not depend on the code it
/// checks. Job ids are the store's: the row id as 19 digits.
/// </summary>
internal sealed class StoreRows(string connectionString)
{
    public Task<IReadOnlyList<JobRow>> JobsAsync() =>
        ReadAsync(
            "SELECT id, name, state, attempt, created_at, scheduled_at, lease_owner, lease_expires_at FROM bellhop.jobs ORDER BY id",
            null,
            ReadJob);

    public async Task<JobRow> JobAsync(string jobId) =>
        (await ReadAsync(
            "SELECT id, name, state, attempt, created_at, scheduled_at, lease_owner, lease_expires_at FROM bellhop.jobs WHERE id = @id",
            command => command.Parameters.AddWithValue("id", Id(jobId)),
            ReadJob)).Single();

    public Task<IReadOnlyList<TransitionRow>> TransitionsAsync(string jobId) =>
        ReadAsync(
            "SELECT from_state, to_state, reason, node, at FROM bellhop.job_transitions WHERE job_id = @id ORDER BY id",
            command => command.Parameters.AddWithValue("id", Id(jobId)),
            reader => new TransitionRow(
                reader.IsDBNull(0) ? null : (JobState)reader.GetInt32(0),
                (JobState)reader.GetInt32(1),
                (JobTransitionReason)reader.GetInt32(2),
                reader.GetString(3),
                Time(reader, 4)!.Value));

    public Task<IReadOnlyList<OccurrenceRow>> OccurrencesAsync(string name) =>
        ReadAsync(
            "SELECT name, scheduled_for, job_id FROM bellhop.recurring_occurrences WHERE name = @name ORDER BY id",
            command => command.Parameters.AddWithValue("name", name),
            reader => new OccurrenceRow(reader.GetString(0), Time(reader, 1)!.Value, reader.IsDBNull(2) ? null : JobId(reader.GetInt64(2))));

    public Task<IReadOnlyList<RecurringRow>> RecurringAsync() =>
        ReadAsync(
            "SELECT name, schedule, next_run_at FROM bellhop.recurring_jobs ORDER BY name",
            null,
            reader => new RecurringRow(reader.GetString(0), reader.GetString(1), Time(reader, 2)));

    public Task<IReadOnlyList<NodeRow>> NodesAsync() =>
        ReadAsync(
            "SELECT node, names, last_heartbeat_at FROM bellhop.nodes ORDER BY node",
            null,
            reader => new NodeRow(reader.GetString(0), reader.GetFieldValue<string[]>(1), Time(reader, 2)!.Value));

    /// <summary>The schema version the store records in its state row.</summary>
    public async Task<int> SchemaVersionAsync() =>
        (await ReadAsync("SELECT schema_version FROM bellhop.store_state", null, reader => reader.GetInt32(0))).Single();

    /// <summary>Waits until the job is in <paramref name="state"/>, and returns its row.</summary>
    public Task<JobRow> UntilStateAsync(string jobId, JobState state, TimeSpan? timeout = null) =>
        Poll.UntilAsync(() => JobAsync(jobId), job => job.State == state, $"job {jobId} is {state}", timeout);

    public static string JobId(long id) => id.ToString("D19", CultureInfo.InvariantCulture);

    private static long Id(string jobId) => long.Parse(jobId, CultureInfo.InvariantCulture);

    private static JobRow ReadJob(NpgsqlDataReader reader) => new(
        JobId(reader.GetInt64(0)),
        reader.GetString(1),
        (JobState)reader.GetInt32(2),
        reader.GetInt32(3),
        Time(reader, 4)!.Value,
        Time(reader, 5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        Time(reader, 7));

    private static DateTimeOffset? Time(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : new DateTimeOffset(reader.GetDateTime(ordinal), TimeSpan.Zero);

    private async Task<IReadOnlyList<T>> ReadAsync<T>(string sql, Action<NpgsqlCommand>? parameters, Func<NpgsqlDataReader, T> read)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AcceptanceRun.Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        parameters?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(AcceptanceRun.Ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(AcceptanceRun.Ct))
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
