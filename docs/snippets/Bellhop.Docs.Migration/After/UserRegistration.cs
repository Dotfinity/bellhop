using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

#region bellhop-enqueue
public sealed class UserRegistration(IJobClient jobs)
{
    public async Task RegisterAsync(Guid userId, CancellationToken ct)
    {
        await jobs.EnqueueAsync(new SendWelcomeEmail(userId), ct: ct);
    }
}
#endregion
