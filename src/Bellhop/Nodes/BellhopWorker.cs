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
    RetentionCleanupDuty cleanup,
    RecurringTriggerDuty triggers,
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

    /// <summary>How the start entry shows the queues: in order, each with its weight under weighted round-robin.</summary>
    public string DescribeQueues() =>
        Options.QueueWeights.Count == 0
            ? string.Join(", ", Queues)
            : string.Join(", ", Queues.Select(queue => string.Create(
                CultureInfo.InvariantCulture, $"{queue} (weight {Options.QueueWeights.GetValueOrDefault(queue)})")));

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>The jobs the claim loop runs and the slot time they have held, for the node's metrics samples.</summary>
    public SlotUsage Usage => claims.Usage;

    /// <summary>Whether the worker has started and none of its loops has ended or faulted since.</summary>
    public bool IsAlive => IsRunning && claims.IsAlive && promotion.IsAlive && recovery.IsAlive && heartbeat.IsAlive && cleanup.IsAlive && triggers.IsAlive;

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
            cleanup.Start(store);
            triggers.Start(store);
            claims.Start(store, Queues, ConcurrencyLimit, Options.QueueWeights, Options.LongRunningLimit);
            var queues = DescribeQueues();
            var concurrency = DescribeConcurrency();
            BellhopLog.WorkerStarted(logger, queues, concurrency);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops claiming: once this returns, the worker claims no job. The time its running jobs get to finish,
    /// ShutdownTimeout, is counted from here.
    /// </summary>
    public Task StopClaimingAsync(CancellationToken ct) => IsRunning ? claims.StopClaimingAsync(ct) : Task.CompletedTask;

    /// <summary>
    /// Stops claiming, then the duties, then drains: the running jobs get until ShutdownTimeout has passed, or
    /// <paramref name="ct"/> is cancelled, to finish, and those still running are then handed back to other nodes. The
    /// duties stop first, so a draining node recovers no lease, promotes no job and triggers no recurring job, and the
    /// drain cannot use up the time they need to stop.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 0) == 1)
        {
            try
            {
                await claims.StopClaimingAsync(ct).ConfigureAwait(false);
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
                    try
                    {
                        await heartbeat.StopAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            await cleanup.StopAsync(ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            await triggers.StopAsync(ct).ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                await claims.DrainAsync(ct).ConfigureAwait(false);
            }

            BellhopLog.WorkerStopped(logger);
        }
    }
}
