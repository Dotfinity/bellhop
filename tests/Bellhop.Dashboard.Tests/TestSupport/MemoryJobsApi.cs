using Bellhop.Jobs;
using Bellhop.Storage.Conformance;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The jobs API of a <see cref="TestApp"/> whose node uses an in-memory store on a clock the test sets, with the job
/// type of <see cref="JobsApiChecks.WelcomeNames"/> registered.
/// </summary>
internal sealed class MemoryJobsApi : JobsApi
{
    private readonly TestApp _app;
    private readonly ConformanceQueryStore _jobs;
    private readonly InMemoryConformanceStore _memory;

    private MemoryJobsApi(TestApp app, InMemoryConformanceStore memory, ConformanceQueryStore jobs)
        : base(jobs, app.Client, TestApp.Path)
    {
        _app = app;
        _memory = memory;
        _jobs = jobs;
    }

    public static async Task<MemoryJobsApi> StartAsync()
    {
        var memory = new InMemoryConformanceStore();
        var jobs = new ConformanceQueryStore(memory);
        var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b => b.UseStore(jobs.Store).AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
        await app.StartAsync();
        return new MemoryJobsApi(app, memory, jobs);
    }

    /// <summary>Runs <paramref name="check"/> on a new app of its own.</summary>
    public static async Task RunAsync(Func<JobsApi, Task> check)
    {
        await using var api = await StartAsync();
        await check(api);
    }

    public override Task ExpireLeaseAsync(JobId id)
    {
        _memory.Clock.Advance(QueryStore.Lease + TimeSpan.FromSeconds(1));
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _jobs.DisposeAsync();
    }
}
