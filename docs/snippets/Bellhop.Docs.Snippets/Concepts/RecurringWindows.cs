using Bellhop.Scheduling;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The snippet that limits a recurring job to a validity window in code, wrapped in a method that gives it its builder.</summary>
public static class RecurringWindows
{
    /// <summary>Declares the year-end report, every night at 02:00 UTC in December 2026 only.</summary>
    /// <param name="bellhop">The Bellhop builder.</param>
    public static void Register(BellhopBuilder bellhop)
    {
        ArgumentNullException.ThrowIfNull(bellhop);

        #region validity-window
        bellhop.AddRecurring<NightlyReport>("year-end-report", "0 2 * * *", options: new RecurringJobOptions
        {
            ActiveFrom = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            ActiveUntil = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero),
        });
        #endregion
    }
}
