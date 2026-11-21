// Jobs/SendFollowUpEmail.cs
using Bellhop.Attributes;
using Bellhop.Jobs;

[JobName("SendFollowUpEmail")]
public sealed record SendFollowUpEmail(Guid UserId) : IJob;

public sealed class SendFollowUpEmailHandler(IEmailSender email) : IJobHandler<SendFollowUpEmail>
{
    public Task HandleAsync(SendFollowUpEmail job, JobContext ctx, CancellationToken ct)
        => email.SendFollowUpAsync(job.UserId, ct);
}
