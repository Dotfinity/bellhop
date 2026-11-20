using Bellhop.Health;
using Bellhop.Logging;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that moves due scheduled and failed jobs to enqueued, and starts the recurring jobs' waiting
/// occurrences whose turn has come. Only the worker runs it, so a node without AddWorker promotes nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every worker node runs it at once, with no leader: the store moves each due job, and starts each waiting
/// occurrence, in one atomic step against its own clock, so each is promoted or started exactly once. It runs right
/// away and then every PollInterval, and again at once after a full batch. The node's clock only paces it; whether a
/// job is due is the store's decision.
/// </para>
/// <para>
/// The two steps fail apart: a failing promotion does not hold back waiting occurrences, nor the other way round, and
/// only promotion is reported to <see cref="HealthSignals"/>. While the store keeps failing, only the first failure of
/// each and then one a minute are warnings, so an outage does not flood the log.
/// </para>
/// </remarks>
internal sealed class PromotionDuty(
    IOptions<BellhopOptions> options,
    HealthSignals health,
    NodeIdentity node,
    RecurringOccurrences occurrences,
    TimeProvider time,
    ILogger<PromotionDuty> logger) : IDisposable
{
    public const int BatchSize = 1000;

    public static readonly TimeSpan RepeatedWarningInterval = FailureStreak.RepeatedWarningInterval;

    private CancellationTokenSource? _stopping;
    private Task? _loop;

    /// <summary>Whether the duty is running, or not started yet: false once its loop has ended or faulted.</summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

    public void Start(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_loop is not null)
        {
            return;
        }

        _stopping = new CancellationTokenSource();
        var stopping = _stopping.Token;
        _loop = Task.Run(() => RunAsync(store, stopping), CancellationToken.None);
    }

    /// <summary>Stops the duty and waits for the pass in progress, if any, to end.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (_loop is null || _stopping is null)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.WaitAsync(ct).ConfigureAwait(false);
        _stopping.Dispose();
        _loop = null;
        _stopping = null;
    }

    /// <summary>Ends a duty the host disposes without stopping it first.</summary>
    public void Dispose()
    {
        _stopping?.Cancel();
        _stopping?.Dispose();
    }

    private async Task RunAsync(IJobStore store, CancellationToken stopping)
    {
        var interval = options.Value.PollInterval;
        var failures = new FailureStreak(time);
        var occurrenceFailures = new FailureStreak(time);
        while (!stopping.IsCancellationRequested)
        {
            var fullBatch = false;
            try
            {
                fullBatch = await PromoteAsync(store, stopping).ConfigureAwait(false);
                health.Promotion.PassSucceeded();
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.PromotionRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                health.Promotion.PassFailed();
                if (failures.Failed())
                {
                    BellhopLog.PromotionFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.PromotionStillFailing(logger, failures.Count, interval, exception);
                }
            }

            try
            {
                fullBatch |= await occurrences.StartWaitingAsync(store, stopping).ConfigureAwait(false) >= RecurringOccurrences.BatchSize;
                if (occurrenceFailures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.WaitingOccurrencesRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (occurrenceFailures.Failed())
                {
                    BellhopLog.WaitingOccurrencesStartFailed(logger, occurrenceFailures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.WaitingOccurrencesStillFailing(logger, occurrenceFailures.Count, interval, exception);
                }
            }

            if (fullBatch)
            {
                continue;
            }

            try
            {
                await Task.Delay(interval, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <returns>Whether a full batch moved, so more jobs may be due now.</returns>
    private async Task<bool> PromoteAsync(IJobStore store, CancellationToken stopping)
    {
        var promoted = await store.PromoteDueJobsAsync(BatchSize, node.Id, stopping).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from PromoteDueJobsAsync; it must return the jobs it moved.");
        if (promoted.Count > 0)
        {
            BellhopLog.JobsPromoted(logger, promoted.Count);
        }

        return promoted.Count >= BatchSize;
    }
}
