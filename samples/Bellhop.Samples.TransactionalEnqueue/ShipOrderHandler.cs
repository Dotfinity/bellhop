using Bellhop;
using Bellhop.Jobs;

namespace Bellhop.Samples.TransactionalEnqueue;

/// <summary>Runs <see cref="ShipOrder"/>: marks the order shipped, once.</summary>
public sealed partial class ShipOrderHandler(OrdersDbContext db, TimeProvider time) : IJobHandler<ShipOrder>
{
    /// <inheritdoc />
    public async Task HandleAsync(ShipOrder job, JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(ctx);

        // The job was created in the order's transaction, so it exists only if the order was stored.
        var order = await db.Orders.FindAsync([job.OrderId], ct)
            ?? throw new PermanentJobFailureException($"Order {job.OrderId} does not exist, so it cannot be shipped.");

        // A job can run more than once, so an order already shipped is left as it is. Two runs at the same moment could both
        // pass this check; where that matters, as for a payment, make the write itself conditional, with a concurrency token
        // or an update that only changes an unshipped order.
        if (order.ShippedAt is not null)
        {
            return;
        }

        order.ShippedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        Shipped(ctx.Logger, order.Id);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shipped order {OrderId}.")]
    private static partial void Shipped(ILogger logger, Guid orderId);
}
