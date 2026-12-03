using Hangfire;

namespace Bellhop.Docs.Migration.Before;

#region hangfire-enqueue
public sealed class UserRegistration(IBackgroundJobClient jobs)
{
    public void Register(Guid userId)
    {
        jobs.Enqueue<IEmailSender>(sender => sender.SendWelcomeAsync(userId, CancellationToken.None));
    }
}
#endregion
