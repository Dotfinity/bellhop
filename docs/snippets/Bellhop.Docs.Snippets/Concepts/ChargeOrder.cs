using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

#region idempotent-handler
[JobName("charge-order")]
public sealed record ChargeOrder(Guid OrderId) : IJob;

public sealed class ChargeOrderHandler(IPayments payments) : IJobHandler<ChargeOrder>
{
    public Task HandleAsync(ChargeOrder job, JobContext ctx, CancellationToken ct)
    {
        // The idempotency key makes a second run of the same job charge nothing twice.
        return payments.ChargeOnceAsync(job.OrderId, idempotencyKey: $"charge-order:{job.OrderId}", ct);
    }
}
#endregion
