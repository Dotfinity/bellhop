using Bellhop.Jobs;

public sealed class SendFollowUpEmailHandler : IJobHandler<SendFollowUpEmail>
{
    public Task HandleAsync(SendFollowUpEmail job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
