using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Operations;

#region job-link-job
[JobName("review-order")]
public sealed record ReviewOrder(Guid OrderId, [Sensitive] string CardToken) : IJob;

public sealed class ReviewOrderHandler : IJobHandler<ReviewOrder>
{
    public Task HandleAsync(ReviewOrder job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
#endregion
