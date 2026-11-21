using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>Sends an order's receipt; the snippet's application would email it here.</summary>
public sealed class SendReceiptHandler : IJobHandler<SendReceipt>
{
    /// <inheritdoc/>
    public Task HandleAsync(SendReceipt job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
