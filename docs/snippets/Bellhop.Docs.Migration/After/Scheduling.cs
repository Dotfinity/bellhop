using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>The Bellhop delayed job snippet, wrapped in a method that gives it its variables.</summary>
public static class Scheduling
{
    /// <summary>Schedules a user's follow-up email in three days.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="userId">The user.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The schedule's result.</returns>
    public static async Task<EnqueueResult> ScheduleFollowUpAsync(IJobClient jobs, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region bellhop-schedule
        var result = await jobs.ScheduleAsync(new SendFollowUpEmail(userId), TimeSpan.FromDays(3), ct: ct);
        #endregion

        return result;
    }
}
