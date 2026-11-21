using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL store, on a database of its own, under the continuation checks. The database decides every time with
/// now(), so a lease that has ended and a job old enough for retention are written by moving the stored times back.
/// </summary>
internal sealed class PostgresContinuationStore : ContinuationStore
{
    private readonly PostgreSqlJobStore _store;

    private PostgresContinuationStore(TestDatabase db, PostgreSqlJobStore store)
    {
        Db = db;
        _store = store;
    }

    public override IJobStore Store => _store;

    /// <summary>The store's database, for what a test writes or reads by SQL.</summary>
    public TestDatabase Db { get; }

    public static async Task<PostgresContinuationStore> CreateAsync(PostgresServer server)
    {
        var db = await server.CreateDatabaseAsync();
        return new PostgresContinuationStore(db, await db.CreateMigratedStoreAsync());
    }

    public override async Task<JobId> InsertUnroutableAsync(NewJob job)
    {
        var id = (await _store.CreateJobAsync(job, Client, Ct)).JobId;
        await Db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Unroutable} WHERE id = {PostgresJobs.Number(id)}"));
        return id;
    }

    public override Task ExpireLeaseAsync(JobId id) => Db.MoveBackAsync(id, "lease_expires_at", (int)(Lease.TotalSeconds * 2));

    // Its wait is moved back past UnroutableAfter, and every heartbeat past the node timeout, so no live node takes it.
    public override async Task MakeUnroutableAsync(JobId id)
    {
        await Db.MoveBackAsync(id, "enqueued_at", 120);
        await Db.ExecuteAsync("UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '1 hour'");
        var minute = TimeSpan.FromMinutes(1);
        var marked = await _store.MarkUnroutableJobsAsync(minute, minute, 100, "sweeper", Ct);
        marked.Select(job => job.Id).Should().Equal([id], "job {0} is the only enqueued job", id);
    }

    // Retention reads the latest transition's time, or the creation time of a job with none.
    public override async Task AgeAsync(JobId id, TimeSpan age)
    {
        var seconds = ((long)Math.Ceiling(age.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        var number = PostgresJobs.Number(id);
        await Db.ExecuteAsync($"UPDATE bellhop.job_transitions SET at = at - interval '{seconds} seconds' WHERE job_id = {number}");
        await Db.ExecuteAsync($"UPDATE bellhop.jobs SET created_at = created_at - interval '{seconds} seconds' WHERE id = {number}");
    }

    // Every stored time of the schema moves back, so each wait, lease and retention the database decides with now() has
    // that much longer behind it.
    public override Task PassTimeAsync(TimeSpan time) =>
        Db.ExecuteAsync(
            $$"""
            DO $$
            DECLARE t record;
            BEGIN
                FOR t IN
                    SELECT table_name, string_agg(format('%I = %I - interval %L', column_name, column_name, '{{(long)time.TotalSeconds}} seconds'), ', ') AS moves
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND data_type = 'timestamp with time zone'
                    GROUP BY table_name
                LOOP
                    EXECUTE format('UPDATE bellhop.%I SET %s', t.table_name, t.moves);
                END LOOP;
            END
            $$
            """);

    public override async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        await Db.DisposeAsync();
    }
}
