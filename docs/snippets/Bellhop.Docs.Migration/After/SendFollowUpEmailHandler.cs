using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>Sends a user's follow-up email through the application's email service.</summary>
/// <param name="email">The application's email service.</param>
public sealed class SendFollowUpEmailHandler(IEmailSender email) : IJobHandler<SendFollowUpEmail>
{
    /// <inheritdoc />
    public Task HandleAsync(SendFollowUpEmail job, JobContext ctx, CancellationToken ct)
        => email.SendFollowUpAsync(job.UserId, ct);
}
