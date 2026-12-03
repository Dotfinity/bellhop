using Hangfire;

namespace Bellhop.Docs.Migration.Before;

#region hangfire-attributes
public interface IInvoiceExporter
{
    [AutomaticRetry(Attempts = 3)]
    [Queue("critical")]
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    Task ExportAsync(CancellationToken ct);
}
#endregion
