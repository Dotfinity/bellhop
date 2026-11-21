namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>Mails invoices to customers.</summary>
public interface IInvoiceMailer
{
    /// <summary>Mails one invoice to its customer.</summary>
    /// <param name="invoiceId">The invoice to mail.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <returns>A task that completes once the invoice is sent.</returns>
    Task SendAsync(Guid invoiceId, CancellationToken ct);
}
