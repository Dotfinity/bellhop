namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>Writes a day's invoices to the export folder that other services also write to.</summary>
public interface IInvoiceExporter
{
    /// <summary>Exports the invoices of one day.</summary>
    /// <param name="day">The day whose invoices are exported.</param>
    /// <param name="ct">Cancels the export.</param>
    /// <returns>A task that completes once the invoices are written.</returns>
    Task ExportAsync(DateOnly day, CancellationToken ct);
}
