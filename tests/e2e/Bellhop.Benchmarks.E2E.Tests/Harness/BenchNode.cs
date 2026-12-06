using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// One Bellhop node on a generic host, built as an application builds it: AddBellhop on the host's services, and jobs
/// enqueued through IJobClient, with no configuration from the environment, so only the measure sets options. Logs go
/// to the console at Warning and above, so a failing run is diagnosable.
/// </summary>
public sealed class BenchNode : IAsyncDisposable
{
    /// <summary>How long a node has to run its probe job before the measure gives up on it.</summary>
    public static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan _stopWait = TimeSpan.FromSeconds(30);

    // A reading delayed on its way back blurs the offset by half its round trip; the quickest of a few is the sharpest.
    private const int _clockReadings = 5;

    private readonly IHost _host;
    private bool _stopped;

    private BenchNode(IHost host) => _host = host;

    public IServiceProvider Services => _host.Services;

    public IJobClient Client => Services.GetRequiredService<IJobClient>();

    public BellhopOptions Options => Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

    /// <summary>Builds and starts a node with the recorders registered for the bench jobs' handlers.</summary>
    public static async Task<BenchNode> StartAsync(
        Action<BellhopBuilder> configure, ExecutionRecorder recorder, CronTickRecorder? cronRecorder, CancellationToken ct)
    {
        // Without the defaults, which read every environment variable as configuration: a Bellhop__ or Logging__
        // variable on the machine would otherwise change the measured options or the console's cost unseen. The host,
        // AddBellhop and IConfiguration are the same; Bellhop reads an empty configuration and keeps its defaults.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        ConfigureLogging(builder.Logging);
        builder.Services.AddSingleton(recorder);
        if (cronRecorder is not null)
        {
            builder.Services.AddSingleton(cronRecorder);
        }

        builder.Services.AddBellhop(configure);
        var host = builder.Build();
        try
        {
            await host.StartAsync(ct);
        }
        catch
        {
            host.Dispose();
            throw;
        }

        return new BenchNode(host);
    }

    public static void ConfigureLogging(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        logging.ClearProviders();
        logging.AddConsole();
        logging.SetMinimumLevel(LogLevel.Warning);
    }

    /// <summary>The options in force on this node's worker.</summary>
    public RunOptions OptionsInForce(string store) =>
        RunOptions.For(Options, Services.GetRequiredService<IOptions<BellhopWorkerOptions>>().Value, store);

    /// <summary>
    /// How far the store's clock is ahead of this machine's, from the least uncertain of several readings: a server in
    /// a VM or on another host can differ, and the lags measured against due instants include the difference.
    /// </summary>
    public async Task<ClockOffset> StoreClockOffsetAsync(CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var store = Services.GetRequiredService<IJobStore>();
        var samples = new List<ClockSample>(_clockReadings);
        for (var i = 0; i < _clockReadings; i++)
        {
            var before = time.GetUtcNow();
            var storeNow = await store.GetUtcNowAsync(ct);
            samples.Add(new ClockSample(before, storeNow, time.GetUtcNow()));
        }

        return ClockOffset.FromSamples(samples);
    }

    /// <summary>Enqueues the probe job and waits for its handler, which proves the node runs jobs.</summary>
    /// <exception cref="InvalidOperationException">The probe did not run within <paramref name="wait"/>.</exception>
    public async Task ProbeAsync(ExecutionRecorder recorder, TimeSpan wait, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        await Client.EnqueueAsync(new BenchJob(BenchJob.ProbeSequence), ct: ct);
        await WaitForProbeAsync(recorder, wait, ct);
    }

    /// <summary>Waits for the probe job, enqueued earlier, to run.</summary>
    /// <exception cref="InvalidOperationException">The probe did not run within <paramref name="wait"/>.</exception>
    public static async Task WaitForProbeAsync(ExecutionRecorder recorder, TimeSpan wait, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        if (!await recorder.WaitForStartAsync(BenchJob.ProbeSequence, wait, ct))
        {
            throw new InvalidOperationException(
                $"The node ran no probe job within {wait.TotalSeconds:0} s, so it does not run jobs and the measure has no result. The node's warnings are in the console output.");
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _stopped = true;
        await _host.StopAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_stopped)
            {
                // A measure that failed before its stop still stops the node, so no loop outlives it; bounded, as the
                // test's own token may already be cancelled.
                using var stopping = new CancellationTokenSource(_stopWait, BenchmarkRun.Time);
                try
                {
                    await StopAsync(stopping.Token);
                }
                catch (Exception exception)
                {
                    // The measure has already failed, and its exception, not this one, is the one that says why.
                    BenchmarkRun.ReportCleanupFailure("The node did not stop cleanly", exception);
                }
            }
        }
        finally
        {
            if (_host is IAsyncDisposable asyncHost)
            {
                await asyncHost.DisposeAsync();
            }
            else
            {
                _host.Dispose();
            }
        }
    }
}
