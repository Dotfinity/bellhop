using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// The worker: the claim loop and the background duties, which a node runs only when AddWorker registered it. The
/// Bellhop hosted service starts it once the node has started and stops it first.
/// </summary>
internal sealed class BellhopWorker(IOptions<BellhopWorkerOptions> options, ILogger<BellhopWorker> logger)
{
    private int _running;

    public BellhopWorkerOptions Options => options.Value;

    /// <summary>The queues to drain, in order.</summary>
    public IReadOnlyList<string> Queues => Options.Queues.Count == 0 ? [BellhopWorkerOptions.DefaultQueue] : Options.Queues;

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) == 0)
        {
            var queues = string.Join(", ", Queues);
            var concurrency = Options.Concurrency?.ToString(CultureInfo.InvariantCulture) ?? "default";
            BellhopLog.WorkerStarted(logger, queues, concurrency);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 0) == 1)
        {
            BellhopLog.WorkerStopped(logger);
        }

        return Task.CompletedTask;
    }
}
