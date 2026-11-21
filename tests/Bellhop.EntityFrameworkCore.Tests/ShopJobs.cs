using System.Collections.Concurrent;
using Bellhop.Jobs;

namespace Bellhop.EntityFrameworkCore.Tests;

public sealed record ShipOrder(int OrderId) : IJob;

public sealed class ShipOrderHandler(ShippedOrders shipped) : IJobHandler<ShipOrder>
{
    public Task HandleAsync(ShipOrder job, JobContext ctx, CancellationToken ct)
    {
        shipped.Orders.Enqueue(job.OrderId);
        return Task.CompletedTask;
    }
}

/// <summary>The orders the workers' handlers shipped, in the order they ran.</summary>
public sealed class ShippedOrders
{
    public ConcurrentQueue<int> Orders { get; } = new();
}
