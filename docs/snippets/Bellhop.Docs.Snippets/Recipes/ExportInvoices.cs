using Bellhop.Attributes;
using Bellhop.Jobs;
using Medallion.Threading;

namespace Bellhop.Docs.Snippets.Recipes;

#region lock-from-handler
[JobName("export-invoices")]
public sealed record ExportInvoices(DateOnly Day) : IJob;

public sealed class ExportInvoicesHandler(IDistributedLockProvider locks, IInvoiceExporter exporter) : IJobHandler<ExportInvoices>
{
    public async Task HandleAsync(ExportInvoices job, JobContext ctx, CancellationToken ct)
    {
        // The lock guards the export folder other services also write, which Bellhop itself never needs a lock for.
        // A lock not acquired in time throws TimeoutException, so the attempt fails and is retried.
        await using var handle = await locks.AcquireLockAsync("invoice-export-folder", TimeSpan.FromSeconds(30), ct);
        await exporter.ExportAsync(job.Day, ct);
    }
}
#endregion
