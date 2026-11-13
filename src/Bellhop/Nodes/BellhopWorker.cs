using System.Globalization;
using Bellhop.Execution;
using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The worker: the claim loop and the background duties, which a node runs only when AddWorker registered it. The
/// Bellhop hosted service starts it once the node is running and stops it first.
/// </summary>
internal sealed class BellhopWorker(
    IOptions<BellhopWorkerOptions> options,
    ClaimLoop claims,
    PromotionDuty promotion,
    LeaseRecoveryDuty recovery,
    HeartbeatDuty heartbeat,
    ILogger<BellhopWorker> logger)
{
    private int _running;

    public BellhopWorkerOptions Options => options.Value;

    /// <summary>The queues to drain, in order.</summary>
    public IReadOnlyList<string> Queues => Options.Queues.Count == 0 ? [BellhopWorkerOptions.DefaultQueue] : Options.Queues;

    /// <summary>The most jobs the node holds claims on at once: the configured concurrency, else 2 × ProcessorCount.</summary>
    public int ConcurrencyLimit => Options.Concurrency ?? DefaultConcurrency;

    /// <summary>How the summary and the start entry show the limit, saying where a default came from.</summary>
    public string DescribeConcurrency() =>
        Options.Concurrency is { } configured
            ? configured.ToString(CultureInfo.InvariantCulture)
            : $"{DefaultConcurrency.ToString(CultureInfo.InvariantCulture)} (2 × {Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture)} processors)";

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>Whether the worker has started and none of its loops has ended or faulted since.</summary>
    public bool IsAlive => IsRunning && claims.IsAlive && promotion.IsAlive && recovery.IsAlive && heartbeat.IsAlive;

    private static int DefaultConcurrency => 2 * Environment.ProcessorCount;

    /// <summary>Starts the claim loop and the background duties on the store the node runs on.</summary>
    public Task StartAsync(IJobStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) == 0)
        {
            promotion.Start(store);
            recovery.Start(store);
            heartbeat.Start(store);
            claims.Start(store, Queues, ConcurrencyLimit);
            var queues = string.Join(", ", Queues);
            var concurrency = DescribeConcurrency();
            BellhopLog.WorkerStarted(logger, queues, concurrency);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the duties, then stops claiming and waits for the running jobs as long as <paramref name="ct"/> allows. The
    /// duties go first, so the wait for long jobs cannot use up the time they need.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 0) == 1)
        {
            try
            {
                try
                {
                    try
                    {
                        await promotion.StopAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await recovery.StopAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await heartbeat.StopAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                await claims.StopAsync(ct).ConfigureAwait(false);
            }

            BellhopLog.WorkerStopped(logger);
        }
    }
}
