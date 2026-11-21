using System.Globalization;
using Bellhop.Scheduling;

namespace Bellhop.Docs.Snippets.Recipes;

#region carbon-aware-schedule
/// <summary>
/// Occurs once a day, at the start of the hour from <c>earliest</c> to <c>latest</c> whose typical carbon intensity is
/// lowest (the earliest such hour on a tie), on the recurring job's local clock.
/// </summary>
public sealed class CarbonAwareSchedule : ISchedule
{
    private readonly int[] _hoursBestFirst;
    private readonly string _label;

    /// <param name="earliest">The earliest whole hour to start at.</param>
    /// <param name="latest">The latest whole hour to start at.</param>
    /// <param name="hourlyIntensity">The typical intensity of each local hour 0 to 23, such as the grid operator's gCO2/kWh.</param>
    public CarbonAwareSchedule(TimeOnly earliest, TimeOnly latest, IReadOnlyList<double> hourlyIntensity)
    {
        ArgumentNullException.ThrowIfNull(hourlyIntensity);
        if (earliest.Ticks % TimeSpan.TicksPerHour != 0 || latest.Ticks % TimeSpan.TicksPerHour != 0 || earliest > latest)
        {
            throw new ArgumentException("The window must run from a whole hour to the same or a later whole hour.", nameof(latest));
        }

        if (hourlyIntensity.Count != 24 || hourlyIntensity.Any(value => !double.IsFinite(value) || value < 0))
        {
            throw new ArgumentException("Give 24 finite, non-negative intensities, one per local hour.", nameof(hourlyIntensity));
        }

        _hoursBestFirst = [.. Enumerable.Range(earliest.Hour, latest.Hour - earliest.Hour + 1)
            .OrderBy(hour => hourlyIntensity[hour]).ThenBy(hour => hour)];
        var values = string.Join(",", hourlyIntensity.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        _label = string.Create(CultureInfo.InvariantCulture, $"carbon-aware {earliest:HH:mm}-{latest:HH:mm} [{values}]");
    }

    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, timeZone).DateTime);

        // Today's occurrence may have passed, and a clock change or a skipped date can leave tomorrow without one. Zones
        // do not lose two dates in a row, so the day after has one; the fourth date is a spare.
        for (var day = today; day <= today.AddDays(3); day = day.AddDays(1))
        {
            if (OccurrenceOn(day, timeZone) is { } occurrence && occurrence > after)
            {
                return occurrence;
            }
        }

        return null;
    }

    // The stored label: it changes whenever the window or the profile, and so the occurrences, do.
    public override string ToString() => _label;

    private DateTimeOffset? OccurrenceOn(DateOnly day, TimeZoneInfo timeZone)
    {
        foreach (var hour in _hoursBestFirst)
        {
            var local = day.ToDateTime(new TimeOnly(hour, 0));
            if (timeZone.IsInvalidTime(local))
            {
                continue; // skipped when the clocks go forward: the next best hour that day runs instead
            }

            // An hour the clocks go back over happens twice; its first instance has the larger offset.
            var offset = timeZone.IsAmbiguousTime(local) ? timeZone.GetAmbiguousTimeOffsets(local).Max() : timeZone.GetUtcOffset(local);
            return new DateTimeOffset(local, offset).ToUniversalTime();
        }

        return null;
    }
}
#endregion
