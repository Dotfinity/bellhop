using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// The worker: the claim loop and the background duties, which a node runs only when AddWorker registered it. The
/// Bellhop hosted service starts it once the node is running and stops it first.
/// </summary>
internal sealed class BellhopWorker(IOptions<BellhopWorkerOptions> options, PromotionDuty promotion, ILogger<BellhopWorker> logger)
{
    private int _running;

    public BellhopWorkerOptions Options => options.Value;

    /// <summary>The queues to drain, in order.</summary>
    public IReadOnlyList<string> Queues => Options.Queues.Count == 0 ? [BellhopWorkerOptions.DefaultQueue] : Options.Queues;

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>Starts the background duties on the store the node runs on.</summary>
    public Task StartAsync(IJobStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) == 0)
        {
            promotion.Start(store);
            var queues = string.Join(", ", Queues);
            var concurrency = Options.Concurrency?.ToString(CultureInfo.InvariantCulture) ?? "default";
            BellhopLog.WorkerStarted(logger, queues, concurrency);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 0) == 1)
        {
            await promotion.StopAsync(ct).ConfigureAwait(false);
            BellhopLog.WorkerStopped(logger);
        }
    }
}
