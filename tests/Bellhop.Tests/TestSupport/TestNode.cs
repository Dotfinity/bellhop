using System.Collections.Concurrent;
using Bellhop.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A host built for a startup test: its store's calls, the startup steps it runs and the events Bellhop logs go into
/// one ordered list, and everything it logs is captured.
/// </summary>
internal sealed class TestNode : IDisposable
{
    private readonly Func<RecordingJobStore?> _store;

    private TestNode(IHost host, ConcurrentQueue<string> events, CapturingLoggerProvider logs, Func<RecordingJobStore?> store)
    {
        Host = host;
        Events = events;
        Logs = logs;
        _store = store;
    }

    public IHost Host { get; }

    public ConcurrentQueue<string> Events { get; }

    public CapturingLoggerProvider Logs { get; }

    /// <summary>The recording store, once the node has created it; null before, or when the node uses another one.</summary>
    public RecordingJobStore? Store => _store();

    public BellhopHostedService Node => Host.Node();

    public bool IsRunning => Node.State == NodeState.Running;

    public bool WorkerIsRunning => Host.WorkerIsRunning();

    /// <summary>The order of store calls, startup steps, option validation and Bellhop's log events.</summary>
    public List<string> Order => [.. Events];

    /// <summary>
    /// Builds a node. With <paramref name="storedVersion"/> it uses a recording store at that schema version, created
    /// when the node connects; otherwise it uses whatever <paramref name="configure"/> sets, or the in-memory default.
    /// </summary>
    public static TestNode Create(
        Action<BellhopBuilder>? configure = null,
        int? storedVersion = null,
        int expectedVersion = 1,
        Func<ConcurrentQueue<string>, RecordingJobStore>? store = null,
        IDictionary<string, string?>? configuration = null,
        string? environment = null,
        Action<IServiceCollection, ConcurrentQueue<string>>? services = null)
    {
        var events = new ConcurrentQueue<string>();
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(configuration, environment);
        builder.Logging.AddProvider(logs);
        builder.Logging.AddProvider(new EventOrderLoggerProvider(events));
        builder.Services.AddSingleton<IValidateOptions<BellhopOptions>>(new RecordingValidator(events));

        RecordingJobStore? recording = null;
        builder.Services.AddBellhop(bellhop =>
        {
            if (store is not null)
            {
                bellhop.UseStore(sp => recording = OnNodeClock(store(events), sp));
            }
            else if (storedVersion is { } version)
            {
                bellhop.UseStore(sp => recording = OnNodeClock(new RecordingJobStore(events, version, expectedVersion), sp));
            }

            configure?.Invoke(bellhop);
        });
        services?.Invoke(builder.Services, events);

        return new TestNode(builder.Build(), events, logs, () => recording);
    }

    public Task StartAsync() => Host.StartAsync(TestContext.Current.CancellationToken);

    public Task StopAsync() => Host.StopAsync(TestContext.Current.CancellationToken);

    /// <summary>Starts the host, expects the start to fail, and scans the failure for secrets.</summary>
    public async Task<Exception> StartFailsAsync()
    {
        try
        {
            await StartAsync();
        }
        catch (Exception exception)
        {
            SecretScan.Scan(exception);
            return exception;
        }

        throw new InvalidOperationException("The host's start was expected to fail, but it succeeded.");
    }

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    public void Dispose() => Host.Dispose();

    // The store's clock agrees with the node's, so a worker node's clock check logs no skew into the order.
    private static RecordingJobStore OnNodeClock(RecordingJobStore store, IServiceProvider services)
    {
        store.Clock ??= services.GetRequiredService<TimeProvider>();
        return store;
    }
}
