using Bellhop.Scheduling;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The operate API of a <see cref="TestApp"/> whose node uses an in-memory store on a clock the test sets, with the job
/// type of <see cref="SendWelcomeEmail"/> registered.
/// </summary>
internal sealed class MemoryOperateApi : OperateApi
{
    private readonly TestApp _app;
    private readonly MemoryQueryStore _jobs;

    private MemoryOperateApi(TestApp app, MemoryQueryStore jobs)
        : base(jobs, app.Client)
    {
        _app = app;
        _jobs = jobs;
    }

    public override IRecurringJobManager Manager => _app.App.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>The app, for what only the in-memory tests read, such as its log.</summary>
    public TestApp App => _app;

    /// <summary>The store's clock, which only the test moves.</summary>
    public ManualClock Clock => _jobs.Clock;

    public static async Task<MemoryOperateApi> StartAsync()
    {
        var jobs = new MemoryQueryStore();
        var app = TestApp.Create(
            "Production",
            Map,
            b => b.UseStore(jobs.Store).AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
        await app.StartAsync();
        return new MemoryOperateApi(app, jobs);
    }

    /// <summary>Runs <paramref name="check"/> on a new app of its own.</summary>
    public static async Task RunAsync(Func<OperateApi, Task> check)
    {
        await using var api = await StartAsync();
        await check(api);
    }

    public override Task TickAsync()
    {
        _jobs.Clock.Now += TimeSpan.FromSeconds(1);
        return Task.CompletedTask;
    }

    protected override async ValueTask DisposeHostAsync()
    {
        await _app.DisposeAsync();
        await _jobs.DisposeAsync();
    }
}
