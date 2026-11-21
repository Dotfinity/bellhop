using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// The startup check that every recurring job this node's code declares can be stored: its name, schedule, time mode
/// and zone, policies and payload. It needs no store, so an invalid declaration fails the start before the node
/// connects. It runs on every node, with or without the worker.
/// </summary>
internal sealed class RecurringDefinitionCheck(DeclaredRecurringJobs code) : INodeStartupStep
{
    public NodeStartupStage Stage => NodeStartupStage.NeedsNoStore;

    public Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = code.Declared;
        return Task.CompletedTask;
    }
}
