using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The HTTP job handler as AddHttpJobs registers it, run directly without a worker, so a property can try many
/// allowlists, resolutions and responses quickly. Requests reach <see cref="Transport"/>, through the registration
/// <see cref="HttpJobNode.Recorded"/> and the default one.
/// </summary>
internal sealed class HttpJobHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private HttpJobHarness(ServiceProvider services, RecordingHttpHandler transport, FakeHostResolver resolver, CapturingLoggerProvider logs)
    {
        _services = services;
        Transport = transport;
        Resolver = resolver;
        Logs = logs;
    }

    public RecordingHttpHandler Transport { get; }

    public FakeHostResolver Resolver { get; }

    public CapturingLoggerProvider Logs { get; }

    /// <summary>The services, for a test that builds clients of a registration itself.</summary>
    public IServiceProvider Services => _services;

    public FakeTimeProvider Clock => (FakeTimeProvider)_services.GetRequiredService<TimeProvider>();

    public static HttpJobHarness Create(IReadOnlyList<string> allowlist, int maxRedirects = 0, Action<IServiceCollection>? configure = null)
    {
        var transport = new RecordingHttpHandler();
        var resolver = new FakeHostResolver();
        var logs = new CapturingLoggerProvider();
        var clock = new FakeTimeProvider(JobNode.Start);
        var services = new ServiceCollection();
        services.AddLogging(l => l.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton<TimeProvider>(clock);
        services.AddBellhop(b => b
            .UseStore(new InMemoryJobStore(clock))
            .AddClient()
            .AddHttpJobs()
            .Configure(o =>
            {
                o.DestinationAllowlist = allowlist;
                o.MaxRedirects = maxRedirects;
            }));
        services.Replace(ServiceDescriptor.Singleton<IHostResolver>(resolver));
        services.AddHttpClient(HttpJobNode.Recorded).ConfigurePrimaryHttpMessageHandler(() => transport).UseForBellhopHttpJobs();
        services.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        configure?.Invoke(services);
        return new HttpJobHarness(services.BuildServiceProvider(), transport, resolver, logs);
    }

    /// <summary>Runs the job's handler once, as an attempt would, with a fresh context unless one is given.</summary>
    public async Task<HttpJobResponse> RunAsync(HttpRequestJob job, JobContext? context = null, CancellationToken? ct = null)
    {
        await using var scope = _services.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<IJobHandler<HttpRequestJob, HttpJobResponse>>();
        return await handler.HandleAsync(job, context ?? NewContext(), ct ?? TestContext.Current.CancellationToken);
    }

    public static JobContext NewContext() => JobContext.CreateForTest(jobName: HttpRequestJob.JobName);

    public ValueTask DisposeAsync() => _services.DisposeAsync();
}
