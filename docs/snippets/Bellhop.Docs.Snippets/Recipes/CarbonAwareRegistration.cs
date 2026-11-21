using Bellhop.Scheduling;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The snippet that declares a recurring job on the carbon-aware schedule, wrapped in a method that gives it its variables.</summary>
public static class CarbonAwareRegistration
{
    /// <summary>Declares the recommendations job in the night's greenest hour, Berlin time.</summary>
    /// <param name="bellhop">The Bellhop builder.</param>
    /// <param name="profile">The 24 hourly carbon intensities of a typical day.</param>
    public static void Register(BellhopBuilder bellhop, IReadOnlyList<double> profile)
    {
        ArgumentNullException.ThrowIfNull(bellhop);

        #region carbon-aware-registration
        bellhop.AddRecurring<RecalculateRecommendations>(
            "recalculate-recommendations",
            new CarbonAwareSchedule(new TimeOnly(1, 0), new TimeOnly(5, 0), profile),
            options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" });
        #endregion
    }
}
