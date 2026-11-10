namespace Bellhop.Tests;

/// <summary>A daylight-saving change: the instant it happens, and the offsets before and after it.</summary>
public sealed record ZoneTransition(DateTimeOffset At, TimeSpan Before, TimeSpan After)
{
    public bool IsGap => After > Before;

    /// <summary>The local wall time just before the change, where a gap starts or a repeated range ends.</summary>
    public DateTime LocalBefore => new(At.UtcTicks + Before.Ticks);

    /// <summary>The local wall time just after the change, where a gap ends or a repeated range starts.</summary>
    public DateTime LocalAfter => new(At.UtcTicks + After.Ticks);
}

public static class ScheduleTesting
{
    public static readonly TimeZoneInfo Berlin = ScheduleTimeZone.FindIanaZone("Europe/Berlin");
    public static readonly TimeZoneInfo NewYork = ScheduleTimeZone.FindIanaZone("America/New_York");

    /// <summary>Zones that observe daylight saving, with whole-hour, half-hour and midnight changes in both hemispheres.</summary>
    public static readonly string[] DaylightSavingZones =
    [
        "Europe/Berlin", "Europe/London", "America/New_York", "America/St_Johns", "America/Santiago", "America/Havana",
        "America/Sao_Paulo", "Australia/Sydney", "Australia/Lord_Howe", "Pacific/Auckland", "Asia/Tehran",
    ];

    public static DateTimeOffset At(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
        new(year, month, day, hour, minute, second, TimeSpan.Zero);

    public static DateTime LocalTime(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    /// <summary>The occurrences found by calling GetNextOccurrence from each previous one.</summary>
    public static List<DateTimeOffset> Occurrences(ISchedule schedule, DateTimeOffset after, int count, TimeZoneInfo? zone = null)
    {
        var occurrences = new List<DateTimeOffset>(count);
        var current = after;
        while (occurrences.Count < count && Schedule.NextOccurrence(schedule, current, zone ?? TimeZoneInfo.Utc) is { } next)
        {
            occurrences.Add(next);
            current = next;
        }

        return occurrences;
    }

    /// <summary>The occurrences after <paramref name="from"/> up to and including <paramref name="to"/>.</summary>
    public static List<DateTimeOffset> OccurrencesBetween(ISchedule schedule, TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to)
    {
        var occurrences = new List<DateTimeOffset>();
        var current = from;
        while (Schedule.NextOccurrence(schedule, current, zone) is { } next && next <= to)
        {
            occurrences.Add(next);
            current = next;
        }

        return occurrences;
    }

    /// <summary>
    /// The zone's changes in one year, found from its offsets alone: a scan an hour (or <paramref name="step"/>) at
    /// a time, then a search to the tick. A coarser scan misses changes that are undone within one step.
    /// </summary>
    public static List<ZoneTransition> Transitions(TimeZoneInfo zone, int year, TimeSpan? step = null)
    {
        var stride = step ?? TimeSpan.FromHours(1);
        var transitions = new List<ZoneTransition>();
        var end = At(year + 1, 1, 1);
        for (var hour = At(year, 1, 1); hour < end; hour += stride)
        {
            var before = zone.GetUtcOffset(hour);
            if (zone.GetUtcOffset(hour + stride) == before)
            {
                continue;
            }

            long unchanged = hour.UtcTicks;
            long changed = (hour + stride).UtcTicks;
            while (changed - unchanged > 1)
            {
                var middle = unchanged + ((changed - unchanged) / 2);
                if (zone.GetUtcOffset(new DateTimeOffset(middle, TimeSpan.Zero)) == before)
                {
                    unchanged = middle;
                }
                else
                {
                    changed = middle;
                }
            }

            var at = new DateTimeOffset(changed, TimeSpan.Zero);
            transitions.Add(new ZoneTransition(at, before, zone.GetUtcOffset(at)));
        }

        return transitions;
    }

    /// <summary>A random zone with daylight saving and one of its changes of the wanted kind in a random year.</summary>
    public static (TimeZoneInfo Zone, ZoneTransition Transition) RandomTransition(Random random, bool? gap)
    {
        while (true)
        {
            var zone = ScheduleTimeZone.FindIanaZone(random.Pick(DaylightSavingZones));
            var candidates = Transitions(zone, random.Next(2000, 2038))
                .Where(t => gap is null || t.IsGap == gap)
                .ToList();
            if (candidates.Count > 0)
            {
                return (zone, random.Pick(candidates));
            }
        }
    }

    public static long FloorToSecond(long ticks) => ticks - (ticks % TimeSpan.TicksPerSecond);

    public static long CeilingToSecond(long ticks)
    {
        var remainder = ticks % TimeSpan.TicksPerSecond;
        return remainder == 0 ? ticks : ticks + TimeSpan.TicksPerSecond - remainder;
    }
}
