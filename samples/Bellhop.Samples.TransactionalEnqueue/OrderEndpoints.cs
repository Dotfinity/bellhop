using Bellhop.EntityFrameworkCore;

namespace Bellhop.Samples.TransactionalEnqueue;

/// <summary>The application's order endpoints.</summary>
public static class OrderEndpoints
{
    /// <summary>
    /// Maps <c>POST /orders</c>, which stores an order and enqueues its <see cref="ShipOrder"/> in one transaction, and
    /// answers 200 with the order's id, or 400 for a body without a valid customer name.
    /// </summary>
    /// <param name="endpoints">The application's endpoints.</param>
    /// <returns>The endpoint, for conventions such as an authorization requirement.</returns>
    public static RouteHandlerBuilder MapOrderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints.MapPost("/orders", async (PlaceOrder request, OrdersDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Customer) || request.Customer.Length > Order.MaxCustomerLength)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["customer"] = [$"Give the customer's name, at most {Order.MaxCustomerLength} characters."],
                });
            }

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var order = new Order { Id = Guid.NewGuid(), Customer = request.Customer.Trim() };
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            // Written in the context's open transaction: no worker sees the job before the commit, and a rollback, or a
            // failure before the commit, leaves neither the order nor the job.
            await db.EnqueueAsync(new ShipOrder(order.Id), ct: ct);
            await transaction.CommitAsync(ct);

            return Results.Ok(new { OrderId = order.Id });
        });
    }
}
