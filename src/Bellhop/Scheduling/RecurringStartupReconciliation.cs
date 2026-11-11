using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// The last startup step of a worker node: creates the recurring jobs its code declares that are not stored, and
/// brings the stored code-defined ones up to date with its code, before the node is marked running.
/// </summary>
internal sealed class RecurringStartupReconciliation(RecurringReconciler reconciler) : INodeStartupStep
{
    public NodeStartupStage Stage => NodeStartupStage.Reconcile;

    public Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return reconciler.ReconcileAtStartAsync(store, ct);
    }
}
