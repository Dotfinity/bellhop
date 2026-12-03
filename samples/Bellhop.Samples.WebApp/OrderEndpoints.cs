using Bellhop;
using Bellhop.Jobs;
using Bellhop.Samples.Jobs;

namespace Bellhop.Samples.WebApp;

/// <summary>The web app's endpoints that create jobs.</summary>
public static class OrderEndpoints
{
    /// <summary>
    /// Maps <c>POST /orders/{orderId}/confirmation</c>, which enqueues the confirmation of an order the application has
    /// stored and answers 202 with the job's id.
    /// </summary>
    /// <param name="endpoints">The application's endpoints.</param>
    /// <returns>The endpoint, for conventions such as an authorization requirement.</returns>
    public static RouteHandlerBuilder MapOrderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints.MapPost("/orders/{orderId:guid}/confirmation", async (Guid orderId, IJobClient jobs, CancellationToken ct) =>
        {
            // The key makes a repeated request, such as a client's retry, return the job already created for the order.
            var result = await jobs.EnqueueAsync(
                new SendOrderConfirmation(orderId),
                new EnqueueOptions { UniqueKey = $"order-confirmation:{orderId}" },
                ct);
            return Results.Accepted(value: new { JobId = result.JobId.ToString(), result.WasDuplicate });
        });
    }
}
