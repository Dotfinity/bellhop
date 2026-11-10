using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests;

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
                bellhop.UseStore(_ => recording = store(events));
            }
            else if (storedVersion is { } version)
            {
                bellhop.UseStore(_ => recording = new RecordingJobStore(events, version, expectedVersion));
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
}

/// <summary>A startup step that records that it ran, and fails when given a failure.</summary>
internal sealed class RecordingStep(NodeStartupStage stage, ConcurrentQueue<string> events, Exception? failure = null) : INodeStartupStep
{
    public NodeStartupStage Stage => stage;

    public Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        events.Enqueue($"step {stage}");
        return failure is null ? Task.CompletedTask : Task.FromException(failure);
    }
}

/// <summary>Records when the node's options are first validated; it accepts every value.</summary>
internal sealed class RecordingValidator(ConcurrentQueue<string> events) : IValidateOptions<BellhopOptions>
{
    private int _validated;

    public ValidateOptionsResult Validate(string? name, BellhopOptions options)
    {
        if (Interlocked.Exchange(ref _validated, 1) == 0)
        {
            events.Enqueue("options validated");
        }

        return ValidateOptionsResult.Success;
    }
}

internal static class StartupSteps
{
    public static void AddStep(this IServiceCollection services, NodeStartupStage stage, ConcurrentQueue<string> events, Exception? failure = null) =>
        services.AddSingleton<INodeStartupStep>(new RecordingStep(stage, events, failure));

    public static void AddStepInEveryStage(this IServiceCollection services, ConcurrentQueue<string> events)
    {
        foreach (var stage in Enum.GetValues<NodeStartupStage>())
        {
            services.AddStep(stage, events);
        }
    }
}
