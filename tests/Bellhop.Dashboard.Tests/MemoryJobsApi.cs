using Bellhop.Jobs;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The jobs API of a <see cref="TestApp"/> whose node uses an in-memory store on a clock the test sets, with the job
/// type of <see cref="JobsApiChecks.WelcomeNames"/> registered.
/// </summary>
internal sealed class MemoryJobsApi : JobsApi
{
    private readonly TestApp _app;
    private readonly MemoryQueryStore _jobs;

    private MemoryJobsApi(TestApp app, MemoryQueryStore jobs)
        : base(jobs, app.Client, TestApp.Path)
    {
        _app = app;
        _jobs = jobs;
    }

    public static async Task<MemoryJobsApi> StartAsync()
    {
        var jobs = new MemoryQueryStore();
        var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b => b.UseStore(jobs.Store).AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
        await app.StartAsync();
        return new MemoryJobsApi(app, jobs);
    }

    /// <summary>Runs <paramref name="check"/> on a new app of its own.</summary>
    public static async Task RunAsync(Func<JobsApi, Task> check)
    {
        await using var api = await StartAsync();
        await check(api);
    }

    public override Task ExpireLeaseAsync(JobId id)
    {
        _jobs.Clock.Now += QueryStore.Lease + TimeSpan.FromSeconds(1);
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _jobs.DisposeAsync();
    }
}
