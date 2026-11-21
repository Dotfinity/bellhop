using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The continuation snippet, wrapped in a method that gives it its variables.</summary>
public static class Continuations
{
    /// <summary>Charges the order, and sends its receipt once the charge has succeeded.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="orderId">The order to charge.</param>
    /// <param name="ct">Cancels the calls.</param>
    /// <returns>The charge's result and the receipt's.</returns>
    public static async Task<(EnqueueResult Charge, EnqueueResult Receipt)> ChargeThenSendReceiptAsync(IJobClient jobs, Guid orderId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region continuation
        var charge = await jobs.EnqueueAsync(new ChargeOrder(orderId), ct: ct);
        // Awaits the charge: enqueued once it has succeeded, cancelled if it is cancelled.
        var receipt = await jobs.ContinueWithAsync(charge.JobId, new SendReceipt(orderId), ContinuationCondition.OnSuccess, ct: ct);
        #endregion

        return (charge, receipt);
    }
}
