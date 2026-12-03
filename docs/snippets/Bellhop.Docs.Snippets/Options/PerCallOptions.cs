using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>The per-call options snippet, wrapped in a method that gives it its variables.</summary>
public static class PerCallOptions
{
    /// <summary>Enqueues a customer's sync with settings of its own, unless an active job already syncs it.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="customerId">The customer to sync.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <returns>The enqueue's result.</returns>
    public static async Task<EnqueueResult> EnqueueSyncAsync(IJobClient jobs, Guid customerId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region enqueue-options
        var result = await jobs.EnqueueAsync(
            new SyncCustomer(customerId),
            new EnqueueOptions
            {
                Queue = "integrations",
                UniqueKey = $"sync-customer:{customerId}",
                Tags = ["crm"],
                Timeout = TimeSpan.FromMinutes(2),
            },
            ct);
        #endregion

        return result;
    }
}
