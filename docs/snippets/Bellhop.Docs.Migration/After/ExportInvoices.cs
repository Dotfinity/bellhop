using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

#region bellhop-attributes
[JobName("export-invoices")]
[Retry(4)]
[Queue("critical")]
[Concurrency("export-invoices")]
public sealed record ExportInvoices : IJob;
#endregion
