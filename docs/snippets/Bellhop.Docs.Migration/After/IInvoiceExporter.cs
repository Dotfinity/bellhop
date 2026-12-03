namespace Bellhop.Docs.Migration.After;

/// <summary>The application's invoice export, which the attributes snippet's handler calls.</summary>
public interface IInvoiceExporter
{
    /// <summary>Exports the invoices not exported yet.</summary>
    /// <param name="ct">Cancels the export.</param>
    /// <returns>A task that completes once the invoices are exported.</returns>
    Task ExportAsync(CancellationToken ct);
}
