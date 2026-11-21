using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The unique-key snippet, wrapped in a method that gives it its variables.</summary>
public static class UniqueKeys
{
    /// <summary>Enqueues a charge for the order unless an active job already charges it.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="orderId">The order to charge.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <returns>The enqueue's result.</returns>
    public static async Task<EnqueueResult> EnqueueChargeAsync(IJobClient jobs, Guid orderId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region unique-key
        var result = await jobs.EnqueueAsync(new ChargeOrder(orderId), new EnqueueOptions { UniqueKey = $"charge-order:{orderId}" }, ct);
        // result.WasDuplicate is true when an active job already held the key; result.JobId is then that job's id.
        #endregion

        return result;
    }
}
