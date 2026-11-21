using Bellhop.Dashboard.Tests;
using Bellhop.Jobs;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The jobs API of a <see cref="DashboardHost"/> on a database of its own, whose jobs the checks write through a store
/// of their own on the same database, with the job type of <see cref="JobsApiChecks.WelcomeNames"/> registered.
/// </summary>
internal sealed class PostgresJobsApi : JobsApi
{
    private readonly PostgresQueryStore _jobs;
    private readonly DashboardHost _host;

    private PostgresJobsApi(PostgresQueryStore jobs, DashboardHost host)
        : base(jobs, host.Client, DashboardHost.Path)
    {
        _jobs = jobs;
        _host = host;
    }

    /// <summary>Runs <paramref name="check"/> on a new database and host of its own.</summary>
    public static async Task RunAsync(PostgresServer server, Func<JobsApi, Task> check)
    {
        var jobs = await PostgresQueryStore.CreateAsync(server);
        DashboardHost host;
        try
        {
            host = await DashboardHost.StartAsync(
                jobs.Db.ConnectionString, bellhop: b => b.AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>());
        }
        catch
        {
            await jobs.DisposeAsync();
            throw;
        }

        await using var api = new PostgresJobsApi(jobs, host);
        await check(api);
    }

    // The database's clock cannot be moved, so the lease is moved back instead.
    public override Task ExpireLeaseAsync(JobId id) => _jobs.Db.MoveBackAsync(id, "lease_expires_at", 120);

    public override async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _jobs.DisposeAsync();
    }
}
