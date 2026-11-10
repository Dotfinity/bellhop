using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests;

public static class HostingTesting
{
    /// <summary>
    /// A host with no default configuration sources, so only what a test adds is configured, besides the canary
    /// secrets. Everything it logs is scanned for them.
    /// </summary>
    /// <param name="findings">Where the scan records what it finds; the suite's findings when null.</param>
    public static HostApplicationBuilder Builder(
        IDictionary<string, string?>? configuration = null,
        string? environment = null,
        ConcurrentQueue<string>? findings = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true, EnvironmentName = environment });
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

        // The scan sees every level, though the host's minimum stays Information: secrets tend to leak in Debug.
        builder.Logging.AddProvider(new SecretScanningLoggerProvider(findings));
        builder.Logging.AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace);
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

/// <summary>
/// A store that records its creation and every call, in the order they happen. Its schema state and reachability are
/// set by the test; migrating moves the stored version up, one version per migration.
/// </summary>
public sealed class RecordingJobStore : IJobStore
{
    private readonly ConcurrentQueue<string> _events;
    private bool _migrated;

    public RecordingJobStore(ConcurrentQueue<string> events, int storedVersion = 1, int expectedVersion = 1)
    {
        _events = events;
        StoredVersion = storedVersion;
        ExpectedVersion = expectedVersion;
        _events.Enqueue("store created");
    }

    public const string Script = "BellhopSchema.GetScript(\"recording\", fromVersion)";

    public int StoredVersion { get; private set; }

    public int ExpectedVersion { get; }

    /// <summary>Thrown by every schema call, as by a store that cannot be reached.</summary>
    public Exception? Unreachable { get; init; }

    /// <summary>Thrown by MigrateAsync once it has applied the migrations up to <see cref="MigrationFailsAfter"/>.</summary>
    public Exception? MigrationFailure { get; init; }

    public int? MigrationFailsAfter { get; init; }

    /// <summary>The version MigrateAsync stops at without failing; the expected version when null.</summary>
    public int? MigrationStopsAt { get; init; }

    /// <summary>The version another node migrated the store to before this node's MigrateAsync, which then applies nothing.</summary>
    public int? MigratedMeanwhileTo { get; init; }

    /// <summary>Thrown by GetSchemaAsync once MigrateAsync has run, as by a store that drops the connection after migrating.</summary>
    public Exception? ReadFailureAfterMigration { get; init; }

    /// <summary>What ToString gives; a connection string makes the store a trap for anything that prints it.</summary>
    public string? Description { get; init; }

    public IReadOnlyList<SchemaMigration> Applied { get; private set; } = [];

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => Record<DateTimeOffset>(nameof(GetUtcNowAsync));

    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        _events.Enqueue($"store {nameof(GetSchemaAsync)}");
        if (Unreachable is not null)
        {
            throw Unreachable;
        }

        if (_migrated && ReadFailureAfterMigration is not null)
        {
            throw ReadFailureAfterMigration;
        }

        return Task.FromResult(new StoreSchema(StoredVersion, ExpectedVersion, Script));
    }

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        _events.Enqueue($"store {nameof(MigrateAsync)}");
        _migrated = true;
        if (MigratedMeanwhileTo is { } version)
        {
            StoredVersion = version;
            return Task.FromResult<IReadOnlyList<SchemaMigration>>([]);
        }

        var applied = new List<SchemaMigration>();
        var target = MigrationFailure is null ? MigrationStopsAt ?? ExpectedVersion : MigrationFailsAfter ?? StoredVersion;
        while (StoredVersion < target)
        {
            StoredVersion++;
            applied.Add(new SchemaMigration(StoredVersion, $"step {StoredVersion}"));
        }

        Applied = [.. Applied, .. applied];
        if (MigrationFailure is not null)
        {
            throw MigrationFailure;
        }

        return Task.FromResult<IReadOnlyList<SchemaMigration>>(applied);
    }

    public override string ToString() => Description ?? base.ToString()!;

    // The job operations are not recorded: the worker's promotion and claims poll in the background, outside the
    // start's order.
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(StoreCapabilities.None);

    public Task<JobId> CreateJobAsync(NewJob job, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) => Task.FromResult<JobInfo?>(null);

    public Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, string node, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobId>>([]);

    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) => Task.FromResult<ClaimedJob?>(null);

    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        Task.FromResult<DateTimeOffset?>(null);

    public Task<bool> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<bool> MarkJobFailedAsync(
        JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobTransition>?>(null);

    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) => Task.FromResult(false);

    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) =>
        Task.FromResult(new ProcessingControls { MaintenanceOn = false, Queues = [] });

    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobId>>([]);

    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobInfo>>([]);

    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeRecord>>([]);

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

/// <summary>Adds the name of each event Bellhop logs to a store's event list, so a test sees logs and store calls in one order.</summary>
public sealed class EventOrderLoggerProvider(ConcurrentQueue<string> events) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Bellhop.", StringComparison.Ordinal) && !categoryName.StartsWith("Bellhop.Tests", StringComparison.Ordinal)
            ? new EventOrderLogger(events)
            : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose()
    {
    }

    private sealed class EventOrderLogger(ConcurrentQueue<string> events) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name is { } name)
            {
                events.Enqueue($"log {name}");
            }
        }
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
