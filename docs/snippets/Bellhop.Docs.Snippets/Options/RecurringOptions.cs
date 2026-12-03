using Bellhop.Scheduling;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>The recurring options snippet, wrapped in a method that gives it its builder.</summary>
public static class RecurringOptions
{
    /// <summary>Declares the daily digest at 08:00 Berlin time on weekdays.</summary>
    /// <param name="bellhop">The Bellhop builder.</param>
    public static void Register(BellhopBuilder bellhop)
    {
        ArgumentNullException.ThrowIfNull(bellhop);

        #region recurring-options
        bellhop.AddRecurring<SendDailyDigest>("daily-digest", "0 8 * * 1-5", options: new RecurringJobOptions
        {
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.Skip,
            OverlapPolicy = OverlapPolicy.Queue,
        });
        #endregion
    }
}
