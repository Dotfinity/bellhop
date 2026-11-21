using System.Globalization;

namespace Bellhop.Scheduling;

/// <summary>
/// A schedule limited to a recurring job's validity window: the instants of the schedule from ActiveFrom to
/// ActiveUntil, both included. Every evaluation of a stored job goes through it, so the trigger, the next run, the
/// missed instants and the previews all see only the instants in the window.
/// </summary>
internal sealed class ValidityWindow : ISchedule
{
    private readonly ISchedule _schedule;
    private readonly DateTimeOffset? _from;
    private readonly DateTimeOffset? _until;

    private ValidityWindow(ISchedule schedule, DateTimeOffset? from, DateTimeOffset? until)
    {
        _schedule = schedule;
        _from = from;
        _until = until;
    }

    /// <summary>The schedule limited to the window; the schedule itself when the window has no bound.</summary>
    public static ISchedule Apply(ISchedule schedule, DateTimeOffset? from, DateTimeOffset? until)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return from is null && until is null ? schedule : new ValidityWindow(schedule, from, until);
    }

    /// <summary>What is wrong with a window, or null when each bound is a whole number of seconds and it does not end before it starts.</summary>
    public static string? FindProblem(DateTimeOffset? from, DateTimeOffset? until)
    {
        if (from is { } start && start.UtcTicks % TimeSpan.TicksPerSecond != 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"The ActiveFrom {start:O} is not a whole number of seconds.");
        }

        if (until is { } end && end.UtcTicks % TimeSpan.TicksPerSecond != 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"The ActiveUntil {end:O} is not a whole number of seconds.");
        }

        return from is { } first && until is { } last && last < first
            ? string.Create(CultureInfo.InvariantCulture, $"The ActiveUntil {last:O} is before the ActiveFrom {first:O}.")
            : null;
    }

    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone)
    {
        // One tick before the start, so an instant exactly at ActiveFrom is in the window.
        var from = _from is { } start && after < start ? start.AddTicks(-1) : after;
        var next = Schedule.NextOccurrence(_schedule, from, timeZone);
        return next is { } occurrence && _until is { } until && occurrence > until ? null : next;
    }

    /// <summary>The schedule's own text, which the stored definition keeps; the window is kept apart.</summary>
    public override string? ToString() => _schedule.ToString();
}
