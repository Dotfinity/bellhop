using System.Globalization;
using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Queues;

internal sealed class QueueManager(NodeStore node, ILogger<QueueManager> logger) : IQueueManager
{
    public async Task<bool> PauseAsync(string queue, CancellationToken ct = default)
    {
        RequireQueue(queue);
        var changed = await CallStoreAsync(store => store.SetQueuePausedAsync(queue, true, ct), $"pause queue \"{queue}\"", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.QueuePaused(logger, queue);
        }
        else
        {
            BellhopLog.QueueUnchanged(logger, queue, "paused");
        }

        return changed;
    }

    public async Task<bool> ResumeAsync(string queue, CancellationToken ct = default)
    {
        RequireQueue(queue);
        var changed = await CallStoreAsync(store => store.SetQueuePausedAsync(queue, false, ct), $"resume queue \"{queue}\"", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.QueueResumed(logger, queue);
        }
        else
        {
            BellhopLog.QueueUnchanged(logger, queue, "active");
        }

        return changed;
    }

    public async Task<bool> SetConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct = default)
    {
        RequireQueue(queue);
        if (limit is { } value && value < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit), value, "A queue's concurrency limit must be at least 1. Pause the queue to stop its claims, or pass null to remove the limit.");
        }

        var described = limit?.ToString(CultureInfo.InvariantCulture) ?? "none";
        var changed = await CallStoreAsync(
            store => store.SetQueueConcurrencyLimitAsync(queue, limit, ct), $"set the concurrency limit of queue \"{queue}\" to {described}", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.QueueConcurrencyLimitSet(logger, queue, described);
        }
        else
        {
            var state = $"limited to {described}";
            BellhopLog.QueueUnchanged(logger, queue, state);
        }

        return changed;
    }

    public async Task<bool> StartMaintenanceAsync(CancellationToken ct = default)
    {
        var changed = await CallStoreAsync(store => store.SetMaintenanceAsync(true, ct), "turn the maintenance pause on", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.MaintenanceStarted(logger);
        }
        else
        {
            BellhopLog.MaintenanceUnchanged(logger, "on");
        }

        return changed;
    }

    public async Task<bool> EndMaintenanceAsync(CancellationToken ct = default)
    {
        var changed = await CallStoreAsync(store => store.SetMaintenanceAsync(false, ct), "turn the maintenance pause off", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.MaintenanceEnded(logger);
        }
        else
        {
            BellhopLog.MaintenanceUnchanged(logger, "off");
        }

        return changed;
    }

    public Task<ProcessingControls> GetControlsAsync(CancellationToken ct = default) =>
        CallStoreAsync(
            async store => await store.GetProcessingControlsAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from GetProcessingControlsAsync; it must return the controls."),
            "read the processing controls",
            ct);

    private async Task<T> CallStoreAsync<T>(Func<IJobStore, Task<T>> call, string action, CancellationToken ct)
    {
        var store = node.Get();
        try
        {
            return await call(store).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            BellhopLog.ProcessingControlFailed(logger, action, exception);
            throw;
        }
    }

    // The value is never quoted: it may hold control characters.
    private static void RequireQueue(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
        {
            throw new ArgumentException(
                $"The queue is not a valid queue name. {problem} A queue name is 1 to {NewJob.MaxQueueLength} characters, " +
                "with no control character and no white space at either end.",
                nameof(queue));
        }
    }
}
