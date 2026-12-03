using Hangfire;

namespace Bellhop.Docs.Migration.Before;

/// <summary>The Hangfire recurring job snippet, wrapped in a method that gives it its manager.</summary>
public static class RecurringJobs
{
    /// <summary>Adds the nightly report at 03:00 Sofia time.</summary>
    /// <param name="recurringJobs">The Hangfire recurring job manager.</param>
    public static void AddNightlyReport(IRecurringJobManager recurringJobs)
    {
        ArgumentNullException.ThrowIfNull(recurringJobs);

        #region hangfire-recurring
        recurringJobs.AddOrUpdate<IReportBuilder>(
            "nightly-report",
            reports => reports.BuildNightlyAsync(CancellationToken.None),
            Cron.Daily(3),
            new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Sofia") });
        #endregion
    }
}
