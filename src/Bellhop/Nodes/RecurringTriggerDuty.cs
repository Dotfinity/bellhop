using Bellhop.Logging;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that triggers the recurring jobs that are due (<see cref="RecurringTrigger"/>). Only the worker
/// runs it, so a node without AddWorker triggers nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every worker node runs it at once, with no leader and no lock: each trigger is one compare-and-set write against the
/// store's clock, so each due instant gets at most one occurrence however many nodes poll. It runs right away and then
/// every PollInterval, and again at once after a full batch or a write that lost, up to <see cref="MaxPassesAtOnce"/>
/// passes in a row. The node's clock only paces it; whether a job is due is the store's decision.
/// </para>
/// <para>
/// A pass that fails is retried at the next poll; a trigger whose write failed changed nothing. While the store keeps
/// failing, only the first failure and then one a minute are warnings, so an outage does not flood the log.
/// </para>
/// </remarks>
internal sealed class RecurringTriggerDuty(
    IOptions<BellhopOptions> options,
    RecurringTrigger trigger,
    TimeProvider time,
    ILogger<RecurringTriggerDuty> logger) : IDisposable
{
    /// <summary>
    /// How many passes in a row run at once, without waiting PollInterval, so a store whose writes keep losing cannot
    /// keep the node busy.
    /// </summary>
    public const int MaxPassesAtOnce = 10;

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
        var passesAtOnce = 0;
        while (!stopping.IsCancellationRequested)
        {
            var again = false;
            try
            {
                again = await trigger.TriggerDueAsync(store, stopping).ConfigureAwait(false);
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.RecurringTriggerRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (failures.Failed())
                {
                    BellhopLog.RecurringTriggerFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.RecurringTriggerStillFailing(logger, failures.Count, interval, exception);
                }
            }

            if (again && ++passesAtOnce < MaxPassesAtOnce)
            {
                continue;
            }

            passesAtOnce = 0;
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
}
