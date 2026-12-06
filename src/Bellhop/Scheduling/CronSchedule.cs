using System.Numerics;

namespace Bellhop.Scheduling;

/// <summary>
/// A cron schedule of five fields (minute, hour, day of month, month, day of week) or six, with seconds first.
/// </summary>
/// <remarks>
/// <para>
/// Each field is <c>*</c>, a value, a range <c>a-b</c>, a step <c>*/n</c>, <c>a-b/n</c> or <c>a/n</c> (from a to
/// the field's maximum), or a comma-separated list of these. Months also take JAN to DEC and days of the week SUN
/// to SAT, in any case. Sunday is 0 or 7. Ranges do not wrap around. As in crontab, when the day-of-month and
/// day-of-week fields both start with something other than <c>*</c>, a day that matches either field matches;
/// otherwise a day must match both. An expression that names no date that exists, such as 30 February, is
/// rejected.
/// </para>
/// <para>
/// In a zone with daylight saving, a local time skipped by a change occurs once, at the first whole second after
/// the gap; several skipped times in one gap give that one occurrence. A local time repeated by a change occurs
/// once, at its first instance. In UTC neither ever happens.
/// </para>
/// </remarks>
public sealed class CronSchedule : ISchedule
{
    // Long enough for a day that matches both a restricted day of month and a restricted day of week, such as a
    // Monday 29 February, which can be 40 years away.
    private const int _searchYears = 100;

    // TimeZoneInfo's limit on an offset, so an instant whose local time is a given one lies within this of it.
    private const long _maxOffsetTicks = 14 * TimeSpan.TicksPerHour;

    private readonly ulong _seconds;
    private readonly ulong _minutes;
    private readonly ulong _hours;
    private readonly ulong _daysOfMonth;
    private readonly ulong _months;
    private readonly ulong _daysOfWeek;
    private readonly bool _eitherDayField;

    internal CronSchedule(CronFields fields)
    {
        Expression = fields.Expression;
        _seconds = fields.Seconds;
        _minutes = fields.Minutes;
        _hours = fields.Hours;
        _daysOfMonth = fields.DaysOfMonth;
        _months = fields.Months;
        _daysOfWeek = fields.DaysOfWeek;
        _eitherDayField = fields.EitherDayField;
    }

    /// <summary>Gets the expression, with its fields separated by single spaces.</summary>
    public string Expression { get; }

    /// <summary>Parses a 5- or 6-field cron expression.</summary>
    /// <param name="expression">The expression, such as <c>0 3 * * *</c> or <c>30 0 3 * * MON-FRI</c>.</param>
    /// <returns>The schedule.</returns>
    /// <exception cref="FormatException">The expression is not valid; the message says what is wrong.</exception>
    public static CronSchedule Parse(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return new CronSchedule(ScheduleSyntax.ReadCron(expression));
    }

    /// <summary>Finds the first occurrence strictly after <paramref name="after"/>.</summary>
    /// <param name="after">The instant to search from.</param>
    /// <param name="timeZone">The zone whose wall clock the fields are read in.</param>
    /// <returns>The next occurrence in UTC, or null when it would be later than <see cref="DateTimeOffset.MaxValue"/>.</returns>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        var afterUtc = after.UtcTicks;
        var localTicks = afterUtc + timeZone.GetUtcOffset(after).Ticks;
        if (localTicks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        // Local times map to instants in order, so the first match whose instant is later than after is the next
        // occurrence. Only matches in the second pass of a repeated hour map to instants that are not later.
        var local = new DateTime(Math.Max(0, localTicks));
        while (NextLocalTimeAfter(local) is { } candidate)
        {
            var utc = ToUtcTicks(candidate, timeZone);
            if (utc > DateTime.MaxValue.Ticks)
            {
                return null;
            }

            if (utc > afterUtc)
            {
                return new DateTimeOffset(utc, TimeSpan.Zero);
            }

            local = candidate;
        }

        return null;
    }

    /// <summary>Returns <see cref="Expression"/>.</summary>
    /// <returns>The expression.</returns>
    public override string ToString() => Expression;

    /// <summary>
    /// The instant of the wall-clock time <paramref name="local"/> in <paramref name="zone"/>, as recurring jobs convert
    /// one: a time the zone repeats is its first instance, and a time it skips is the end of the gap, rounded up to the
    /// second. The time's <see cref="DateTime.Kind"/> is ignored.
    /// </summary>
    internal static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return new DateTimeOffset(ToUtcTicks(local, zone), TimeSpan.Zero);
    }

    // The first instant whose local time is the given one, or the gap's end when the zone skips it. Only offsets of
    // instants are used: in zones whose base offset changed, IsInvalidTime, IsAmbiguousTime and GetUtcOffset(DateTime)
    // can disagree with them, and run a valid time late or a repeated one at its second instance.
    private static long ToUtcTicks(DateTime local, TimeZoneInfo zone)
    {
        var first = long.MaxValue;
        foreach (var probe in (ReadOnlySpan<long>)[local.Ticks - _maxOffsetTicks, local.Ticks, local.Ticks + _maxOffsetTicks])
        {
            var utc = local.Ticks - OffsetTicksAt(probe, zone);
            if (utc < first && utc + OffsetTicksAt(utc, zone) == local.Ticks)
            {
                first = utc;
            }
        }

        return first != long.MaxValue ? first : GapEndUtcTicks(local, zone);
    }

    private static long OffsetTicksAt(long utcTicks, TimeZoneInfo zone) =>
        zone.GetUtcOffset(new DateTime(Math.Clamp(utcTicks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc)).Ticks;

    // The first whole second whose local time is later than a local time the zone skips.
    private static long GapEndUtcTicks(DateTime skipped, TimeZoneInfo zone)
    {
        // An offset is at most 14 hours, so a day either side brackets the change.
        var before = Math.Max(0, skipped.Ticks - TimeSpan.TicksPerDay);
        var after = Math.Min(DateTime.MaxValue.Ticks, skipped.Ticks + TimeSpan.TicksPerDay);
        while (after - before > 1)
        {
            var middle = before + ((after - before) / 2);
            var middleLocal = middle + OffsetTicksAt(middle, zone);
            if (middleLocal > skipped.Ticks)
            {
                after = middle;
            }
            else
            {
                before = middle;
            }
        }

        var remainder = after % TimeSpan.TicksPerSecond;
        return remainder == 0 ? after : after + (TimeSpan.TicksPerSecond - remainder);
    }

    private DateTime? NextLocalTimeAfter(DateTime local)
    {
        var ticks = local.Ticks - (local.Ticks % TimeSpan.TicksPerSecond) + TimeSpan.TicksPerSecond;
        if (ticks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        var time = new DateTime(ticks);
        var lastYear = Math.Min(time.Year + _searchYears, DateTime.MaxValue.Year);
        while (time.Year <= lastYear)
        {
            if (!CronFields.Has(_months, time.Month))
            {
                if (time.Year == DateTime.MaxValue.Year && time.Month == 12)
                {
                    return null;
                }

                time = new DateTime(time.Year, time.Month, 1).AddMonths(1);
                continue;
            }

            if (!DayMatches(time))
            {
                if (!TryStartOf(time.Date.Ticks + TimeSpan.TicksPerDay, out time))
                {
                    return null;
                }

                continue;
            }

            var hour = NextValue(_hours, time.Hour);
            if (hour < 0)
            {
                if (!TryStartOf(time.Date.Ticks + TimeSpan.TicksPerDay, out time))
                {
                    return null;
                }

                continue;
            }

            if (hour > time.Hour)
            {
                time = time.Date.AddHours(hour);
            }

            var hourStart = time.Date.Ticks + (time.Hour * TimeSpan.TicksPerHour);
            var minute = NextValue(_minutes, time.Minute);
            if (minute < 0)
            {
                if (!TryStartOf(hourStart + TimeSpan.TicksPerHour, out time))
                {
                    return null;
                }

                continue;
            }

            if (minute > time.Minute)
            {
                time = new DateTime(hourStart + (minute * TimeSpan.TicksPerMinute));
            }

            var minuteStart = hourStart + (time.Minute * TimeSpan.TicksPerMinute);
            var second = NextValue(_seconds, time.Second);
            if (second < 0)
            {
                if (!TryStartOf(minuteStart + TimeSpan.TicksPerMinute, out time))
                {
                    return null;
                }

                continue;
            }

            return new DateTime(minuteStart + (second * TimeSpan.TicksPerSecond));
        }

        return null;
    }

    private bool DayMatches(DateTime date)
    {
        var dayOfMonth = CronFields.Has(_daysOfMonth, date.Day);
        var dayOfWeek = CronFields.Has(_daysOfWeek, (int)date.DayOfWeek);
        return _eitherDayField ? dayOfMonth || dayOfWeek : dayOfMonth && dayOfWeek;
    }

    private static bool TryStartOf(long ticks, out DateTime time)
    {
        if (ticks > DateTime.MaxValue.Ticks)
        {
            time = default;
            return false;
        }

        time = new DateTime(ticks);
        return true;
    }

    // The smallest value in the set that is at least the given one, or -1.
    private static int NextValue(ulong values, int from)
    {
        var remaining = values >> from;
        return remaining == 0 ? -1 : from + BitOperations.TrailingZeroCount(remaining);
    }
}
