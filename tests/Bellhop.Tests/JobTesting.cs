using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests;

/// <summary>
/// A started host with the client, and the worker when asked, on a store the test gives it. Its own clock is a fake
/// that only the test moves, and everything it logs, at every level, is captured.
/// </summary>
internal sealed class JobNode : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);

    private JobNode(IHost host, ObservedStore store, FakeTimeProvider clock, CapturingLoggerProvider logs)
    {
        Host = host;
        Store = store;
        Clock = clock;
        Logs = logs;
    }

    public IHost Host { get; }

    /// <summary>The store as this node sees it; it counts this node's calls.</summary>
    public ObservedStore Store { get; }

    /// <summary>The node's own clock, which paces the worker but decides no due time.</summary>
    public FakeTimeProvider Clock { get; }

    public CapturingLoggerProvider Logs { get; }

    public IJobClient Client => Host.Services.GetRequiredService<IJobClient>();

    public TimeSpan PollInterval => Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval;

    public static async Task<JobNode> StartAsync(
        IJobStore store,
        bool worker = false,
        bool client = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null)
    {
        var node = Create(store, worker, client, configure, configuration, clock);
        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        return node;
    }

    /// <summary>Builds the node without starting it.</summary>
    public static JobNode Create(
        IJobStore store,
        bool worker = false,
        bool client = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null)
    {
        var observed = store as ObservedStore ?? new ObservedStore(store);
        var nodeClock = new FakeTimeProvider(clock ?? Start);
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(configuration);
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddSingleton<TimeProvider>(nodeClock);
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UseStore(observed)
                .AddJob<PlainJob, PlainJobHandler>()
                .AddJob<BlobJob, NoopHandler<BlobJob>>()
                .AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>()
                .AddJob<AttributedJob, NoopHandler<AttributedJob>>()
                .AddJob<BareJob, NoopHandler<BareJob>>();
            if (worker)
            {
                bellhop.AddWorker();
            }
            else if (client)
            {
                bellhop.AddClient();
            }

            configure?.Invoke(bellhop);
        });

        return new JobNode(builder.Build(), observed, nodeClock, logs);
    }

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    /// <summary>
    /// Moves the node's clock on until two more promotion passes have reached the store, so at least one of them read
    /// the store's clock after this call began.
    /// </summary>
    public Task RunPromotionAsync() => RunPromotionAsync([this]);

    public static Task RunPromotionAsync(IReadOnlyList<JobNode> nodes)
    {
        var before = nodes.Select(n => n.Store.PromoteCalls).ToList();
        return Eventually.Async(
            () => nodes.Select((n, i) => n.Store.PromoteCalls >= before[i] + 2).All(passed => passed),
            "every worker node ran promotion",
            () =>
            {
                foreach (var node in nodes)
                {
                    node.Clock.Advance(node.PollInterval);
                }
            });
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Host.StopAsync(CancellationToken.None);
        }
        finally
        {
            Host.Dispose();
        }
    }
}

/// <summary>Waits, in real time, for something the node does in the background.</summary>
internal static class Eventually
{
    public static async Task Async(Func<bool> condition, string what, Action? meanwhile = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            meanwhile?.Invoke();
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>A store's clock that a test sets to any time, backwards included.</summary>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    private long _ticks = now.UtcTicks;

    public DateTimeOffset Now
    {
        get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
    }

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// Passes every call to a store and counts the ones a test watches. A test can make the job calls fail, hold creation
/// until it lets it go, or report other capabilities.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The store it wraps is owned by the test.")]
internal sealed class ObservedStore(IJobStore inner) : IJobStore
{
    private int _promoteCalls;
    private int _capabilityReads;

    public IJobStore Inner => inner;

    public int PromoteCalls => Volatile.Read(ref _promoteCalls);

    public int CapabilityReads => Volatile.Read(ref _capabilityReads);

    /// <summary>The capabilities to report instead of the inner store's.</summary>
    public StoreCapabilities? Capabilities { get; init; }

    /// <summary>Thrown by CreateJobAsync instead of storing the job.</summary>
    public Exception? CreateFailure { get; set; }

    /// <summary>Thrown by GetJobAsync.</summary>
    public Exception? ReadFailure { get; set; }

    /// <summary>Thrown by PromoteDueJobsAsync instead of promoting.</summary>
    public Exception? PromoteFailure { get; set; }

    /// <summary>Awaited by CreateJobAsync before it stores the job.</summary>
    public Task? HoldCreation { get; set; }

    /// <summary>Called on each promotion, before the inner store promotes.</summary>
    public Action? OnPromote { get; set; }

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => inner.GetUtcNowAsync(ct);

    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => inner.GetSchemaAsync(ct);

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => inner.MigrateAsync(ct);

    public async Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _capabilityReads);
        return Capabilities ?? await inner.GetCapabilitiesAsync(ct);
    }

    public async Task<JobId> CreateJobAsync(NewJob job, CancellationToken ct)
    {
        if (HoldCreation is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        return await inner.CreateJobAsync(job, ct);
    }

    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) =>
        ReadFailure is { } failure ? Task.FromException<JobInfo?>(failure) : inner.GetJobAsync(jobId, ct);

    public async Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, CancellationToken ct)
    {
        try
        {
            OnPromote?.Invoke();
            if (PromoteFailure is { } failure)
            {
                throw failure;
            }

            return await inner.PromoteDueJobsAsync(maxCount, ct);
        }
        finally
        {
            Interlocked.Increment(ref _promoteCalls);
        }
    }

    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.AddAsync(jobId, index, value, ct);

    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.RemoveAsync(jobId, index, value, ct);

    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        inner.QueryAsync(index, value, page, ct);

    public Task<long> CountAsync(string index, string value, CancellationToken ct) => inner.CountAsync(index, value, ct);
}

/// <summary>A database transaction that is never used, only passed.</summary>
internal sealed class UnusedTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    public override void Commit() => throw new InvalidOperationException("The transaction is only passed, never used.");

    public override void Rollback() => throw new InvalidOperationException("The transaction is only passed, never used.");
}

internal static class Payloads
{
    /// <summary>The overhead of a BlobJob's payload: <c>{"Data":""}</c>.</summary>
    private const int BlobOverhead = 11;

    /// <summary>A BlobJob whose payload, as the default serializer writes it, is exactly <paramref name="bytes"/> UTF-8 bytes.</summary>
    public static BlobJob Blob(long bytes) => new(new string('x', checked((int)(bytes - BlobOverhead))));

    /// <summary>The id the in-memory store gives its <paramref name="n"/>th job, so a test can tell how many it stored.</summary>
    public static JobId NthId(long n) => new(n.ToString("D19", System.Globalization.CultureInfo.InvariantCulture));
}
