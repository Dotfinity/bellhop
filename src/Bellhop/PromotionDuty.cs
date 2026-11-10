using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// The background duty that moves due scheduled and failed jobs to enqueued. Only the worker runs it, so a node
/// without AddWorker promotes nothing.
/// </summary>
/// <remarks>
/// Every worker node runs it at once, with no leader: the store moves each due job in one atomic step, against its own
/// clock, so each is promoted exactly once. It runs right away and then every PollInterval, and again at once after a
/// full batch. The node's clock only paces it; whether a job is due is the store's decision. While the store keeps
/// failing, only the first failure and then one a minute are warnings, so an outage does not flood the log.
/// </remarks>
internal sealed class PromotionDuty(IOptions<BellhopOptions> options, TimeProvider time, ILogger<PromotionDuty> logger) : IDisposable
{
    public const int BatchSize = 1000;

    public static readonly TimeSpan RepeatedWarningInterval = TimeSpan.FromMinutes(1);

    private CancellationTokenSource? _stopping;
    private Task? _loop;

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
        var failedPasses = 0;
        var lastWarning = DateTimeOffset.MinValue;
        while (!stopping.IsCancellationRequested)
        {
            var fullBatch = false;
            try
            {
                fullBatch = await PromoteAsync(store, stopping).ConfigureAwait(false);
                if (failedPasses > 0)
                {
                    BellhopLog.PromotionRecovered(logger, failedPasses);
                    failedPasses = 0;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                failedPasses++;
                var now = time.GetUtcNow();
                if (failedPasses == 1 || now - lastWarning >= RepeatedWarningInterval)
                {
                    BellhopLog.PromotionFailed(logger, failedPasses, interval, exception);
                    lastWarning = now;
                }
                else
                {
                    BellhopLog.PromotionStillFailing(logger, failedPasses, interval, exception);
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
        var promoted = await store.PromoteDueJobsAsync(BatchSize, stopping).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from PromoteDueJobsAsync; it must return the jobs it moved.");
        if (promoted.Count > 0)
        {
            BellhopLog.JobsPromoted(logger, promoted.Count);
        }

        return promoted.Count >= BatchSize;
    }
}
