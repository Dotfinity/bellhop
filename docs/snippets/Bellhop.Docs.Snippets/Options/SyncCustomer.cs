using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>Copies a customer to the CRM, as the per-call options snippet's job.</summary>
/// <param name="CustomerId">The customer to copy.</param>
[JobName("sync-customer")]
public sealed record SyncCustomer(Guid CustomerId) : IJob;
