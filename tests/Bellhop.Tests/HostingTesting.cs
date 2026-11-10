using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests;

public static class HostingTesting
{
    /// <summary>A host with no default configuration sources, so only what a test adds is configured.</summary>
    public static HostApplicationBuilder Builder(IDictionary<string, string?>? configuration = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

        return builder;
    }

    public static IHost Build(Action<BellhopBuilder>? configure = null, IDictionary<string, string?>? configuration = null)
    {
        var builder = Builder(configuration);
        builder.Services.AddBellhop(configure);
        return builder.Build();
    }

    internal static BellhopHostedService Node(this IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<BellhopHostedService>().Single();

    internal static bool WorkerIsRunning(this IHost host) =>
        host.Services.GetService<BellhopWorker>()?.IsRunning ?? false;
}

/// <summary>A store that records its creation and every call, in the order they happen.</summary>
public sealed class RecordingJobStore : IJobStore
{
    private readonly ConcurrentQueue<string> _events;

    public RecordingJobStore(ConcurrentQueue<string> events)
    {
        _events = events;
        _events.Enqueue("store created");
    }

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => Record<DateTimeOffset>(nameof(GetUtcNowAsync));

    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => Record<bool>(nameof(AddAsync));

    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => Record<bool>(nameof(RemoveAsync));

    public Task<long> CountAsync(string index, string value, CancellationToken ct) => Record<long>(nameof(CountAsync));

    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        Record<IReadOnlyList<JobId>>(nameof(QueryAsync));

    private Task<T> Record<T>(string call)
    {
        _events.Enqueue($"store {call}");
        return Task.FromResult(default(T)!);
    }
}

public sealed record LogEntry(string Category, LogLevel Level, EventId EventId, string Message, Exception? Exception);

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LogEntry(category, logLevel, eventId, formatter(state, exception), exception));
    }
}
