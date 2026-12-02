using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Snippets.Conformance;

#region conformance-store
/// <summary>MyStore under the conformance suite: a database of its own for each test, on a clock only the suite moves.</summary>
public sealed class MyConformanceStore : ConformanceStore
{
    private readonly FakeTimeProvider _clock;
    private readonly MyStoreDatabase _database;

    private MyConformanceStore(FakeTimeProvider clock, MyStoreDatabase database) => (_clock, _database) = (clock, database);

    public override IJobStore Store => _database.Store;

    // The database keeps microseconds.
    public override TimeSpan TimeResolution => TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond);

    // MyStore reads its time from a TimeProvider, so a fake one is its clock, and passing time moves it.
    public static async Task<MyConformanceStore> CreateAsync(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        return new MyConformanceStore(clock, await MyStoreDatabase.CreateAsync(clock, ct));
    }

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct)
    {
        _clock.Advance(time);
        return Task.CompletedTask;
    }

    // A store with its own connection pool, as a second node opens one, so racing callers do not share connections.
    public override Task<IJobStore> OpenNodeAsync(CancellationToken ct) => _database.OpenStoreAsync(ct);

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct) =>
        UpdateJobAsync(id, $"UPDATE jobs SET state = {(int)state} WHERE id = {id.Value}", ct);

    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct) =>
        UpdateJobAsync(id, $"UPDATE jobs SET created_at = {createdAt} WHERE id = {id.Value}", ct);

    public override async Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct) =>
        await _database.ExecuteAsync($"DELETE FROM recurring_occurrences WHERE recurring_name = {recurringName}", ct);

    // Read from the table, not through QueryJobsAsync: some checks test QueryJobsAsync against this.
    public override async Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        var jobs = new List<JobInfo>();
        foreach (var id in await _database.QueryAsync($"SELECT id FROM jobs ORDER BY id", ct))
        {
            jobs.Add(await Store.GetJobAsync(new JobId(id), ct) ?? throw new InvalidOperationException($"Job {id} is gone."));
        }

        return jobs;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _database.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    private async Task UpdateJobAsync(JobId id, FormattableString sql, CancellationToken ct)
    {
        if (await _database.ExecuteAsync(sql, ct) == 0)
        {
            throw new InvalidOperationException($"The store has no job {id}.");
        }
    }
}
#endregion
