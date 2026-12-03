using Bellhop;
using Bellhop.Jobs;
using Bellhop.Samples.MultiTenancy.Reports;
using Bellhop.Samples.MultiTenancy.Tenancy;
using Microsoft.Extensions.Options;

namespace Bellhop.Samples.MultiTenancy;

/// <summary>What the application adds to Bellhop and to its endpoints for its tenants' report jobs.</summary>
public static class MultiTenancySetup
{
    /// <summary>
    /// Registers the report jobs, the services they use, and <see cref="TenantMiddleware"/>, which runs each job for the
    /// tenant its tag names.
    /// </summary>
    /// <param name="bellhop">The application's Bellhop registration.</param>
    /// <returns>The registration.</returns>
    public static BellhopBuilder AddTenantReports(this BellhopBuilder bellhop)
    {
        ArgumentNullException.ThrowIfNull(bellhop);

        // Scoped, so the middleware and the handler, resolved from the same execution scope, share one.
        bellhop.Services.AddScoped<TenantContext>();
        bellhop.Services.AddSingleton<TenantOrders>();
        // Every job of this application runs for a tenant; UseMiddleware<TenantMiddleware>(jobType => ...) would limit
        // the middleware to some job types.
        return bellhop.AddJobsFromAssemblyContaining<ExportOrderReport>().UseMiddleware<TenantMiddleware>();
    }

    /// <summary>
    /// Maps <c>POST /tenants/{tenantId}/order-report</c>, which enqueues a tenant's order report tagged with the tenant
    /// and answers 202 with the job's id, or 404 for a tenant that is not in <see cref="TenantOptions.Known"/>.
    /// </summary>
    /// <param name="endpoints">The application's endpoints.</param>
    /// <returns>The endpoint, for conventions such as an authorization requirement.</returns>
    public static RouteHandlerBuilder MapTenantReportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints.MapPost("/tenants/{tenantId}/order-report", async (
            string tenantId, IOptions<TenantOptions> tenants, IJobClient jobs, CancellationToken ct) =>
        {
            // In a real application the tenant comes from the signed-in user, not the URL; either way, check it before it
            // becomes a tag.
            if (!TenantTag.IsValidTenantId(tenantId) || !tenants.Value.Known.Contains(tenantId, StringComparer.Ordinal))
            {
                return Results.NotFound();
            }

            var result = await jobs.EnqueueAsync(
                new ExportOrderReport(),
                new EnqueueOptions { Tags = [TenantTag.Format(tenantId)] },
                ct);
            return Results.Accepted(value: new { JobId = result.JobId.ToString() });
        });
    }
}
