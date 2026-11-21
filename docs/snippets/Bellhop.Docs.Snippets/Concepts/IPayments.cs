namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The application's payment provider, as the idempotent handler snippet uses it.</summary>
public interface IPayments
{
    /// <summary>Charges an order, once per idempotency key: a call with a key already charged charges nothing.</summary>
    /// <param name="orderId">The order to charge.</param>
    /// <param name="idempotencyKey">The key the provider charges at most once.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes once the order is charged.</returns>
    Task ChargeOnceAsync(Guid orderId, string idempotencyKey, CancellationToken ct);
}
