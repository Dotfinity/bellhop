using Bellhop.Jobs;

namespace Bellhop.Samples.Jobs;

/// <summary>Runs <see cref="SendOrderConfirmation"/> through the application's notifier.</summary>
public sealed class SendOrderConfirmationHandler(IOrderNotifier notifier) : IJobHandler<SendOrderConfirmation>
{
    /// <inheritdoc />
    public Task HandleAsync(SendOrderConfirmation job, JobContext ctx, CancellationToken ct)
        => notifier.SendConfirmationAsync(job.OrderId, ct);
}
