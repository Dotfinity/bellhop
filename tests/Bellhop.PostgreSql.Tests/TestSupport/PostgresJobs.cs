using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Puts a job into a state on the PostgreSQL store through the store's own operations, as nodes would, and reads the
/// jobs the default schema holds. Only Awaiting is written by SQL, as a job that awaits no parent, so no parent's outcome
/// moves it. Times the database decides are moved back by SQL, never waited for.
/// </summary>
internal static class PostgresJobs
{
    /// <summary>The payload every job made here is created with, so a test can show a later call left it unchanged.</summary>
    public const string Payload = "{\"To\":\"p1\",\"Count\":1}";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static int _queues;

    public static TheoryData<JobState> ActiveStates =>
        new(JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable, JobState.Awaiting);

    public static TheoryData<JobState> ActiveStatesButScheduled =>
        new(JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable, JobState.Awaiting);

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a PlainJob, holding <paramref name="key"/> when one is given, in a queue no other job of the test uses, and
    /// moves it into <paramref name="state"/>. A scheduled job is due a day after the database's now, a failed one retries
    /// an hour after its failure.
    /// </summary>
    public static async Task<JobId> InStateAsync(TestDatabase db, PostgreSqlJobStore store, JobState state, string? key = null)
    {
        var queue = string.Create(CultureInfo.InvariantCulture, $"holders-{Interlocked.Increment(ref _queues)}");
        var delay = state == JobState.Scheduled ? TimeSpan.FromDays(1) : (TimeSpan?)null;
        var maxAttempts = state == JobState.DeadLettered ? 1 : 5;
        var creation = await store.CreateJobAsync(new NewJob("PlainJob", Payload, queue, delay: delay, maxAttempts: maxAttempts, uniqueKey: key), "client", Ct);
        creation.Outcome.Should().Be(JobCreationOutcome.Created, "the test needs a new job in {0}", state);
        var id = creation.JobId;
        switch (state)
        {
            case JobState.Scheduled or JobState.Enqueued:
                break;
            case JobState.Awaiting:
                await db.ExecuteAsync(FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Awaiting} WHERE id = {Number(id)}"));
                break;
            case JobState.Cancelled:
                (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
                break;
            case JobState.Unroutable:
                await MakeUnroutableAsync(db, store, id);
                break;
            default:
                var claimed = await store.ClaimJobAsync(new JobClaim("node-a", [queue], ["PlainJob"], Lease), Ct);
                claimed!.Job.Id.Should().Be(id, "the job is the only one in its queue");
                var ended = state switch
                {
                    JobState.Processing => true,
                    JobState.Succeeded => await store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node-a", null, Ct) is not null,
                    JobState.Failed => await store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, "node-a", Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct) is not null,
                    JobState.DeadLettered => await store.MarkJobFailedAsync(
                        id, claimed.LeaseToken, "node-a", Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct) is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
                };
                ended.Should().BeTrue();
                break;
        }

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(state);
        return id;
    }

    /// <summary>
    /// Marks the enqueued job Unroutable: its wait is moved back an hour, and every node's heartbeat too, so the sweep
    /// finds no live node for it whatever earlier heartbeats said.
    /// </summary>
    public static async Task MakeUnroutableAsync(TestDatabase db, PostgreSqlJobStore store, JobId id)
    {
        await db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour' WHERE id = {Number(id)}"));
        await db.ExecuteAsync("UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '1 hour'");
        (await store.MarkUnroutableJobsAsync(FiveMinutes, FiveMinutes, 100, "sweeper", Ct)).Select(j => j.Id).Should().Contain(id);
    }

    /// <summary>Every job the default schema holds, in the order they were created.</summary>
    public static async Task<IReadOnlyList<JobInfo>> AllAsync(TestDatabase db, PostgreSqlJobStore store)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT id FROM bellhop.jobs ORDER BY id", connection);
        var ids = new List<long>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        // Read a few at a time: the conformance suite reads every job back after each step of its random runs, and after
        // calls of thousands of jobs.
        var jobs = new JobInfo[ids.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, ids.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
            async (i, ct) => jobs[i] = (await store.GetJobAsync(new JobId(ids[i].ToString("D19", CultureInfo.InvariantCulture)), ct))!);

        return jobs;
    }

    /// <summary>How many jobs hold <paramref name="key"/> in an active state, read directly from the table.</summary>
    public static Task<long> ActiveHoldersAsync(TestDatabase db, string key) =>
        db.ScalarAsync<long>(
            $"SELECT count(*) FROM bellhop.jobs WHERE unique_key = '{key.Replace("'", "''", StringComparison.Ordinal)}' AND state IN (0, 1, 2, 4, 7, 8)");

    /// <summary>Inserts an Enqueued job holding <paramref name="key"/> in the session's transaction, as another node's create would; its id.</summary>
    public static async Task<long> InsertActiveHolderAsync(Npgsql.NpgsqlConnection session, Npgsql.NpgsqlTransaction transaction, string key)
    {
        await using var command = new Npgsql.NpgsqlCommand(
            FormattableString.Invariant(
                $$"""
                INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks, unique_key)
                VALUES ('PlainJob', 'default', 0, {{(int)JobState.Enqueued}}, '{}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0, @key)
                RETURNING id
                """),
            session,
            transaction);
        command.Parameters.AddWithValue("key", key);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>The job's id as the number the table stores.</summary>
    public static string Number(JobId id) => long.Parse(id.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
}
