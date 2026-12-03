using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>Exports the invoices through the application's invoice export.</summary>
/// <param name="exporter">The application's invoice export.</param>
public sealed class ExportInvoicesHandler(IInvoiceExporter exporter) : IJobHandler<ExportInvoices>
{
    /// <inheritdoc />
    public Task HandleAsync(ExportInvoices job, JobContext ctx, CancellationToken ct) => exporter.ExportAsync(ct);
}
