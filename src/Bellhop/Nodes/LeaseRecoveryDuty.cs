using Bellhop.Events;
using Bellhop.Health;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that takes back the jobs whose lease has ended, because the node running them crashed, was cut
/// off from the store or stalled: each is enqueued again with its attempt counted, cancelled when its cancellation was
/// requested, or dead-lettered at its last attempt. Only the worker runs it, so a node without AddWorker recovers nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every worker node runs it at once, with no leader: the store decides against its own clock which leases have ended
/// and moves each job in one atomic step, so each is taken back once. The maintenance pause does not stop it; it stops
/// only claims. It runs right away and then every PollInterval, and again at once after a full batch, so a lost node's
/// job runs again within about LeaseDuration plus PollInterval. The node's clock only paces it.
/// </para>
/// <para>
/// A job enqueued again raises no event; one dead-lettered or cancelled raises OnDeadLettered or OnCancelled on this
/// node once the store has moved it, in a task of its own, as a run raises its events, so a slow observer holds up
/// neither recovery nor the other events. The continuations their outcomes resolved are reported the same way: each
/// cancelled one raises OnCancelled. While the store keeps failing, only the first failure and then one a minute are warnings. Each pass and each
/// dead letter is reported to <see cref="HealthSignals"/>, as the claim loop's are.
/// </para>
/// </remarks>
internal sealed class LeaseRecoveryDuty(
    IOptions<BellhopOptions> options,
    JobEventDispatcher events,
    ContinuationReporter continuations,
    HealthSignals health,
    BellhopMetrics metrics,
    NodeIdentity node,
    TimeProvider time,
    ILogger<LeaseRecoveryDuty> logger) : IDisposable
{
    public const int BatchSize = 1000;

    private readonly Lock _gate = new();
    private readonly HashSet<Task> _raising = [];
    private StopSignal? _stopping;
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

        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => RunAsync(store, stopping.Token), CancellationToken.None);
    }

    /// <summary>
    /// Stops the duty and waits for the pass in progress, if any, and the events it still raises, to end. A second stop,
    /// made while the first is still waiting, waits for the same.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        await loop.WaitAsync(ct).ConfigureAwait(false);
        Task[] raising;
        lock (_gate)
        {
            raising = [.. _raising];
        }

        await Task.WhenAll(raising).WaitAsync(ct).ConfigureAwait(false);
        Ended(loop, stopping);
    }

    /// <summary>Ends a duty the host disposes without stopping it first, or while a stop is still running.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();

    // Only the first stop to see the loop end clears it, so a later start runs a new loop.
    private void Ended(Task loop, StopSignal stopping)
    {
        if (Interlocked.CompareExchange(ref _loop, null, loop) == loop)
        {
            Interlocked.CompareExchange(ref _stopping, null, stopping);
            stopping.Dispose();
        }
    }

    private async Task RunAsync(IJobStore store, CancellationToken stopping)
    {
        var interval = options.Value.PollInterval;
        var failures = new FailureStreak(time);
        while (!stopping.IsCancellationRequested)
        {
            var fullBatch = false;
            try
            {
                fullBatch = await RecoverAsync(store, stopping).ConfigureAwait(false);
                health.Recovery.PassSucceeded();
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.LeaseRecoveryRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                health.Recovery.PassFailed();
                if (failures.Failed())
                {
                    BellhopLog.LeaseRecoveryFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.LeaseRecoveryStillFailing(logger, failures.Count, interval, exception);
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

    /// <returns>Whether a full batch moved, so more leases may have ended.</returns>
    private async Task<bool> RecoverAsync(IJobStore store, CancellationToken stopping)
    {
        // Not cancelled by stopping: once the store has moved jobs, the node must learn which, to log them and raise their
        // events, and no later pass sees them again.
        var recovered = await store.RecoverExpiredLeasesAsync(BatchSize, node.Id, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from RecoverExpiredLeasesAsync; it must return the jobs it moved.");
        var raised = new List<Task>();
        foreach (var job in recovered)
        {
            var jobEvent = EventOf(job);
            metrics.Interrupted(job);
            switch (job.State)
            {
                case JobState.DeadLettered:
                    BellhopLog.JobDeadLettered(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, JobTransitionReason.Interrupted);
                    health.JobDeadLettered();
                    metrics.DeadLettered(job);
                    raised.Add(TrackAsync(Task.Run(() => events.DeadLetteredAsync(jobEvent, stopping), CancellationToken.None)));
                    break;
                case JobState.Cancelled:
                    BellhopLog.JobCancelledOnLeaseExpiry(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts);
                    raised.Add(TrackAsync(Task.Run(() => events.CancelledAsync(jobEvent, stopping), CancellationToken.None)));
                    break;
                default:
                    BellhopLog.JobInterrupted(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts);
                    break;
            }
        }

        if (recovered.Continuations is { Jobs.Count: > 0 } resolved)
        {
            // After the parents' own events, as on every other path, whether or not those raises failed.
            _ = TrackAsync(Task.Run(
                async () =>
                {
                    await Task.WhenAll(raised).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await continuations.ReportAsync(resolved, stopping).ConfigureAwait(false);
                },
                CancellationToken.None));
        }

        return recovered.Count >= BatchSize;
    }

    private Task TrackAsync(Task raise)
    {
        lock (_gate)
        {
            _raising.Add(raise);
        }

        // Runs at once when the raise has already ended.
        _ = raise.ContinueWith(
            ended =>
            {
                lock (_gate)
                {
                    _raising.Remove(ended);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return raise;
    }

    private JobEvent EventOf(JobInfo job) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node.Id };
}
