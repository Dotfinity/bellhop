using Bellhop.Jobs;
using Bellhop.Samples.MultiTenancy.Tenancy;

namespace Bellhop.Samples.MultiTenancy.Reports;

/// <summary>
/// Runs <see cref="ExportOrderReport"/> for the tenant <see cref="TenantMiddleware"/> set, and returns the report as the
/// job's result.
/// </summary>
public sealed partial class ExportOrderReportHandler(TenantContext tenant, TenantOrders orders)
    : IJobHandler<ExportOrderReport, OrderReport>
{
    /// <inheritdoc />
    public Task<OrderReport> HandleAsync(ExportOrderReport job, JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var totals = orders.For(tenant.TenantId);
        var report = new OrderReport(tenant.TenantId, totals.Count, totals.Sum());
        Exported(ctx.Logger, report.OrderCount, report.TenantId);
        return Task.FromResult(report);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Exported the report of {OrderCount} orders for tenant {TenantId}.")]
    private static partial void Exported(ILogger logger, int orderCount, string tenantId);
}
