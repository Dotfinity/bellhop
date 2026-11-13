using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Execution;

/// <summary>
/// Signals the tokens of this node's handlers whose job's cancellation was requested, wherever the request was made: it
/// reads the requests for the jobs whose lease this node holds every PollInterval, while it runs any.
/// </summary>
/// <remarks>
/// A node running no job reads nothing, so an idle worker costs the store nothing more. While the store keeps failing,
/// only the first failure and then one a minute are warnings; the requests are read again on the next pass.
/// </remarks>
internal sealed class CancellationWatch(IJobStore store, NodeIdentity node, TimeSpan interval, TimeProvider time, ILogger logger)
{
    /// <summary>Reads the requests every interval and signals the runs they name, until <paramref name="stop"/>.</summary>
    /// <param name="runs">The runs this node holds now.</param>
    /// <param name="stop">Ends the watch.</param>
    public async Task RunAsync(Func<IReadOnlyCollection<JobRun>> runs, CancellationToken stop)
    {
        var failures = new FailureStreak(time);
        while (true)
        {
            try
            {
                await Task.Delay(interval, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var current = runs();
            if (current.All(run => run.CancellationRequested))
            {
                continue;
            }

            try
            {
                Mark(current, await ReadAsync(stop).ConfigureAwait(false), signal: true);
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.CancellationCheckRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (failures.Failed())
                {
                    BellhopLog.CancellationCheckFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.CancellationCheckStillFailing(logger, failures.Count, interval, exception);
                }
            }
        }
    }

    /// <summary>Reads the ids of the jobs this node holds whose cancellation was requested.</summary>
    public async Task<IReadOnlyCollection<JobId>> ReadAsync(CancellationToken ct)
    {
        var requested = await store.GetCancellationRequestsAsync(node.Id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetCancellationRequestsAsync; it must return the jobs' ids.");
        return requested.Count == 0 ? [] : requested.ToHashSet();
    }

    /// <summary>
    /// Records the request on each run whose job <paramref name="requested"/> names, once per run, and signals its
    /// handler's token when <paramref name="signal"/> is set.
    /// </summary>
    public void Mark(IReadOnlyCollection<JobRun> runs, IReadOnlyCollection<JobId> requested, bool signal)
    {
        if (requested.Count == 0)
        {
            return;
        }

        foreach (var run in runs)
        {
            if (!requested.Contains(run.Job.Id) || !run.RequestCancellation())
            {
                continue;
            }

            if (signal)
            {
                BellhopLog.JobCancellationSignalled(logger, run.Job.Id, run.Job.Name, run.Job.Attempt, node.Id);

                // The handler's callbacks run on the thread pool; the run's timeout keeps track of them until it is disposed.
                _ = run.Timeout.SignalCancellationAsync();
            }
        }
    }
}
