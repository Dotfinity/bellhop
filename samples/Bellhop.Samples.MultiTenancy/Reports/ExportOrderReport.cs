using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Samples.MultiTenancy.Reports;

/// <summary>
/// Exports the order report of the job's tenant. The tenant is not in the payload: it travels as the job's
/// <see cref="Tenancy.TenantTag"/>.
/// </summary>
[JobName("export-order-report")]
public sealed record ExportOrderReport : IJob<OrderReport>;
