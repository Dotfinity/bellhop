using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// The startup check that no recurring job this node declares, in code or configuration, has the name of a stored job defined at runtime:
/// names are unique across origins, so the start fails rather than leave one of the two unused. It reads only each
/// stored job's name and origin, which every schema version keeps, so it runs before the store is migrated. It is
/// registered by AddWorker: a node without the worker never stores the jobs its code declares, so it declares none.
/// </summary>
internal sealed class RecurringNameCheck(DeclaredRecurringJobs code) : INodeStartupStep
{
    public NodeStartupStage Stage => NodeStartupStage.ReadsStoredData;

    public async Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (code.Declared.Count == 0)
        {
            return;
        }

        var stored = await store.GetRecurringJobsAsync(null, null, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetRecurringJobsAsync; it must return the recurring jobs.");
        var taken = stored
            .Where(job => job.Origin == RecurringJobOrigin.Runtime && code.Declared.ContainsKey(job.Name))
            .Select(job => $"\"{job.Name}\"")
            .ToList();
        if (taken.Count > 0)
        {
            throw new InvalidOperationException(
                "This node's code or configuration declares recurring jobs whose names are already defined at runtime, so the node did not " +
                $"start: {string.Join(", ", taken)}. Recurring job names are unique across code, configuration and runtime. Rename the " +
                "declaration, or remove the runtime-defined job with IRecurringJobManager.RemoveAsync from a node whose code " +
                "does not declare it.");
        }
    }
}
