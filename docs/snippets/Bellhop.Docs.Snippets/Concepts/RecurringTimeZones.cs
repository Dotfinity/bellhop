using Bellhop.Scheduling;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The snippet that declares a recurring job on a local clock in code, wrapped in a method that gives it its builder.</summary>
public static class RecurringTimeZones
{
    /// <summary>Declares the nightly report at 02:00 Berlin time.</summary>
    /// <param name="bellhop">The Bellhop builder.</param>
    public static void Register(BellhopBuilder bellhop)
    {
        ArgumentNullException.ThrowIfNull(bellhop);

        #region time-zone-in-code
        bellhop.AddRecurring<NightlyReport>("nightly-report", "0 2 * * *", options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" });
        #endregion
    }
}
