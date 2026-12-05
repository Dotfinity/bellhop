using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// An application host as Program.cs builds one, with the Bellhop configuration a test gives it (UseRedis among it),
/// a fake clock only the test moves, and every log entry captured and scanned for the canary secrets.
/// </summary>
internal sealed class RedisHost : IAsyncDisposable
{
    private bool _started;
    private bool _disposed;

    private RedisHost(IHost host, CapturingLoggerProvider logs, FakeTimeProvider clock)
    {
        Host = host;
        Logs = logs;
        Clock = clock;
    }

    public IHost Host { get; }

    public CapturingLoggerProvider Logs { get; }

    /// <summary>The host's clock, which paces its waits, the migration lock's included.</summary>
    public FakeTimeProvider Clock { get; }

    public IJobClient Client => Host.Services.GetRequiredService<IJobClient>();

    /// <summary>The store the host resolves, created on first use.</summary>
    public IJobStore Store => Host.Services.GetRequiredService<IJobStore>();

    /// <param name="configure">Configures Bellhop: the store, and the client or the worker.</param>
    /// <param name="configuration">The host's configuration, under "Bellhop:" for its options.</param>
    /// <param name="clock">The host's clock; a fake at the present when null.</param>
    /// <param name="services">Adds services of the application, such as its own multiplexer.</param>
    public static RedisHost Create(
        Action<BellhopBuilder> configure,
        IDictionary<string, string?>? configuration = null,
        FakeTimeProvider? clock = null,
        Action<IServiceCollection>? services = null)
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(configuration);
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        clock ??= new FakeTimeProvider(DateTimeOffset.UtcNow);
        builder.Services.AddSingleton<TimeProvider>(clock);
        services?.Invoke(builder.Services);
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.AddJob<PlainJob, PlainJobHandler>().AddJob<BlobJob, NoopHandler<BlobJob>>();
            configure(bellhop);
        });
        return new RedisHost(builder.Build(), logs, clock);
    }

    public async Task StartAsync()
    {
        await Host.StartAsync(TestContext.Current.CancellationToken);
        _started = true;
    }

    /// <summary>Starts the host; returns the failure, scanned for the canary secrets, or null when it started.</summary>
    public async Task<Exception?> TryStartAsync()
    {
        try
        {
            await StartAsync();
            return null;
        }
        catch (Exception exception)
        {
            SecretScan.Scan(exception);
            return exception;
        }
    }

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_started)
        {
            await Host.StopAsync(CancellationToken.None);
        }

        if (Host is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
        else
        {
            Host.Dispose();
        }
    }
}
