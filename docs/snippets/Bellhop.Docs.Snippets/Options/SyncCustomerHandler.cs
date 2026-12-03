using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>Copies a customer to the CRM; the snippet's application would call the CRM here.</summary>
public sealed class SyncCustomerHandler : IJobHandler<SyncCustomer>
{
    /// <inheritdoc />
    public Task HandleAsync(SyncCustomer job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
