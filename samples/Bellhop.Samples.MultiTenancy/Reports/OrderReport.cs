namespace Bellhop.Samples.MultiTenancy.Reports;

/// <summary>A tenant's order report, the result of <see cref="ExportOrderReport"/>.</summary>
/// <param name="TenantId">The tenant the report is for.</param>
/// <param name="OrderCount">How many orders the tenant has.</param>
/// <param name="Total">The sum of their totals.</param>
public sealed record OrderReport(string TenantId, int OrderCount, decimal Total);
