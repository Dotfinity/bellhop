namespace Bellhop.Samples.TransactionalEnqueue;

/// <summary>An order, the application's own data, stored by <see cref="OrdersDbContext"/>.</summary>
public sealed class Order
{
    /// <summary>The most characters a customer's name has.</summary>
    public const int MaxCustomerLength = 200;

    /// <summary>The order's id.</summary>
    public Guid Id { get; set; }

    /// <summary>The name of the customer who placed it.</summary>
    public required string Customer { get; set; }

    /// <summary>When <see cref="ShipOrder"/> shipped it; null until then.</summary>
    public DateTimeOffset? ShippedAt { get; set; }
}
