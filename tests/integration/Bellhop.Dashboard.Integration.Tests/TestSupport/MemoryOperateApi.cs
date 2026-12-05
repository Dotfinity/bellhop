using Bellhop.Scheduling;
using Bellhop.Storage.Conformance;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The operate API of a <see cref="TestApp"/> whose node uses an in-memory store on a clock the test sets, with the job
/// type of <see cref="SendWelcomeEmail"/> registered.
/// </summary>
internal sealed class MemoryOperateApi : OperateApi
{
    private readonly TestApp _app;
    private readonly ConformanceQueryStore _jobs;
    private readonly InMemoryConformanceStore _memory;

    private MemoryOperateApi(TestApp app, InMemoryConformanceStore memory, ConformanceQueryStore jobs)
        : base(jobs, app.Client)
    {
        _app = app;
        _memory = memory;
        _jobs = jobs;
    }

    public override IRecurringJobManager Manager => _app.App.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>The app, for what only the in-memory tests read, such as its log.</summary>
    public TestApp App => _app;

    /// <summary>The store's clock, which only the test moves.</summary>
    public FakeTimeProvider Clock => _memory.Clock;

    public static async Task<MemoryOperateApi> StartAsync()
    {
        var memory = new InMemoryConformanceStore();
        var jobs = new ConformanceQueryStore(memory);
        var app = TestApp.Create(
            "Production",
            Map,
            b => b.UseStore(jobs.Store).AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>(),
            recordingStore: false);
        await app.StartAsync();
        return new MemoryOperateApi(app, memory, jobs);
    }

    /// <summary>Runs <paramref name="check"/> on a new app of its own.</summary>
    public static async Task RunAsync(Func<OperateApi, Task> check)
    {
        await using var api = await StartAsync();
        await check(api);
    }

    public override Task TickAsync()
    {
        _memory.Clock.Advance(TimeSpan.FromSeconds(1));
        return Task.CompletedTask;
    }

    protected override async ValueTask DisposeHostAsync()
    {
        await _app.DisposeAsync();
        await _jobs.DisposeAsync();
    }
}
