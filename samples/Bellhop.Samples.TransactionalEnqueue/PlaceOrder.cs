namespace Bellhop.Samples.TransactionalEnqueue;

/// <summary>The body of <c>POST /orders</c>.</summary>
/// <param name="Customer">The name of the customer placing the order.</param>
public sealed record PlaceOrder(string Customer);
