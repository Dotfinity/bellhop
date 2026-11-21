// Anywhere, via DI
using Bellhop.Jobs;

public sealed class RegisterUser(IJobClient jobs)
{
    public async Task RegisterAsync(User user)
    {
        await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));
        await jobs.ScheduleAsync(new SendFollowUpEmail(user.Id), delay: TimeSpan.FromDays(3));
    }
}
