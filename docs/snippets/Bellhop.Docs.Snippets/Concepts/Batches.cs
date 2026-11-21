using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The batch snippet, wrapped in a method that gives it its variables.</summary>
public static class Batches
{
    /// <summary>Quotes each of an order's shipments, and charges the order once every quote has succeeded.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="orderId">The order to charge.</param>
    /// <param name="parcelsPerShipment">How many parcels each shipment holds.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The batch's id, and the result of each quote and of the charge.</returns>
    public static async Task<BatchResult> QuoteThenChargeAsync(
        IJobClient jobs, Guid orderId, IReadOnlyList<int> parcelsPerShipment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(parcelsPerShipment);

        #region batch
        // Stored in one step: the quotes, and the charge that awaits all of them.
        var batch = await jobs.CreateBatchAsync(
            $"quotes of order {orderId}",
            [.. parcelsPerShipment.Select(parcels => new BatchJob(new QuoteShipping(parcels)))],
            [new BatchContinuation(new ChargeOrder(orderId), ContinuationCondition.OnBatchSucceeded)],
            ct);
        #endregion

        return batch;
    }
}
