using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The writers of one worker node, made by <see cref="Release.Writers"/>, as the test calls them: its manager, the trigger's
/// passes and the reconciler's, on the store it was made for, with what the node declares.
/// </summary>
internal sealed class RecurringWriters(
    IJobStore store, IRecurringJobManager manager, RecurringTrigger trigger, RecurringReconciler reconciler, DeclaredRecurringJobs declared)
{
    public IRecurringJobManager Manager => manager;

    /// <summary>The recurring jobs the node declares, in code and in configuration as last applied.</summary>
    public DeclaredRecurringJobs Declared => declared;

    public RecurringTrigger Trigger => trigger;

    /// <summary>
    /// One trigger pass, and the passes the duty runs at once after it while a write lost, so the trigger reads the job
    /// again and decides anew as it does on a node.
    /// </summary>
    public async Task TriggerAsync(CancellationToken ct)
    {
        for (var pass = 0; pass < 10; pass++)
        {
            if (!(await trigger.TriggerDueAsync(store, ct)).RunAgain)
            {
                return;
            }
        }
    }

    /// <summary>What the node's start reconciles: it creates or updates each job it declares.</summary>
    public Task StartAsync(CancellationToken ct) => reconciler.ReconcileAtStartAsync(store, ct);

    /// <summary>
    /// A scheduler pass of the node's reconciler and the next one, which reads again and decides anew what a write of
    /// the first that lost was about.
    /// </summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        await reconciler.ReconcilePassAsync(store, ct);
        await reconciler.ReconcilePassAsync(store, ct);
    }
}
