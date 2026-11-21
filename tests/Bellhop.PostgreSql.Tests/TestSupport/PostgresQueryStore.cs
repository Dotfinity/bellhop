using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL store, on a database of its own, under the jobs-list checks. The database sets a job's creation time
/// with now(), so the time a check asks for, and the Unroutable and Awaiting states, are written by SQL.
/// </summary>
internal sealed class PostgresQueryStore : QueryStore
{
    private readonly TestDatabase _db;
    private readonly PostgreSqlJobStore _store;

    private PostgresQueryStore(TestDatabase db, PostgreSqlJobStore store)
    {
        _db = db;
        _store = store;
    }

    public override IJobStore Store => _store;

    /// <summary>The store's database, for what a check writes or reads by SQL.</summary>
    public TestDatabase Db => _db;

    public static async Task<PostgresQueryStore> CreateAsync(PostgresServer server)
    {
        var db = await server.CreateDatabaseAsync();
        return new PostgresQueryStore(db, await db.CreateMigratedStoreAsync());
    }

    public override Task<IReadOnlyList<JobInfo>> AllJobsAsync() => PostgresJobs.AllAsync(_db, _store);

    public override async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        await _db.DisposeAsync();
    }

    protected override async Task<JobId> CreateAtAsync(NewJob job, DateTimeOffset createdAt)
    {
        var id = (await _store.CreateJobAsync(job, "client", Ct)).JobId;
        await _db.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE bellhop.jobs SET created_at = '{createdAt.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00' WHERE id = {PostgresJobs.Number(id)}"));
        return id;
    }

    protected override async Task<JobId> InsertAsync(NewJob job, JobState state, DateTimeOffset createdAt)
    {
        var id = await CreateAtAsync(job, createdAt);
        await _db.ExecuteAsync(FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)state} WHERE id = {PostgresJobs.Number(id)}"));
        return id;
    }
}
