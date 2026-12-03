using Hangfire;

namespace Bellhop.Docs.Migration.Before;

/// <summary>The Hangfire delayed job snippet, wrapped in a method that gives it its variables.</summary>
public static class Scheduling
{
    /// <summary>Schedules a user's follow-up email in three days.</summary>
    /// <param name="jobs">The Hangfire job client.</param>
    /// <param name="userId">The user.</param>
    /// <returns>The scheduled job's id.</returns>
    public static string ScheduleFollowUp(IBackgroundJobClient jobs, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region hangfire-schedule
        var jobId = jobs.Schedule<IEmailSender>(sender => sender.SendFollowUpAsync(userId, CancellationToken.None), TimeSpan.FromDays(3));
        #endregion

        return jobId;
    }
}
