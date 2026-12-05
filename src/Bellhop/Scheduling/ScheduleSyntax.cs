using System.Collections.ObjectModel;
using System.Globalization;

namespace Bellhop.Scheduling;

/// <summary>
/// The text form of a schedule: a 5- or 6-field cron expression, or an interval written <c>@every</c> and a TimeSpan.
/// It decides alone which texts are schedules, for <c>Schedule.Parse</c> and for the analyzer that
/// checks [Recurring] at build time, so the two cannot disagree.
/// </summary>
/// <remarks>
/// Bellhop.Analyzers compiles this file too, for netstandard2.0: it may use only APIs that netstandard2.0 has, and
/// nothing else from this assembly but <see cref="CronFields"/>.
/// </remarks>
internal static class ScheduleSyntax
{
    public const string IntervalPrefix = "@every";

    private static readonly CronField _seconds = new("second", 0, 59, []);
    private static readonly CronField _minutes = new("minute", 0, 59, []);
    private static readonly CronField _hours = new("hour", 0, 23, []);
    private static readonly CronField _daysOfMonth = new("day-of-month", 1, 31, []);
    private static readonly CronField _months = new(
        "month", 1, 12, ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"]);

    // 7 is Sunday as well as 0; it is folded into 0 after parsing.
    private static readonly CronField _daysOfWeek = new(
        "day-of-week", 0, 7, ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"]);

    /// <summary>
    /// Reads a schedule's text: the fields of a cron expression, or null for an interval, which is then in
    /// <paramref name="interval"/>.
    /// </summary>
    /// <exception cref="FormatException">The text is not a schedule; the message says what is wrong.</exception>
    public static CronFields? Read(string text, out TimeSpan interval)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '@')
        {
            interval = default;
            return ReadCron(trimmed);
        }

        interval = ReadInterval(text, trimmed);
        return null;
    }

    /// <summary>Reads a 5- or 6-field cron expression.</summary>
    /// <exception cref="FormatException">The expression is not valid; the message says what is wrong.</exception>
    public static CronFields ReadCron(string expression)
    {
        var fields = expression.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is not (5 or 6))
        {
            throw Invalid(
                expression,
                $"it has {fields.Length} fields; a cron expression has 5 (minute, hour, day of month, month, day of week) or 6 (seconds first)");
        }

        var offset = fields.Length - 5;
        var seconds = offset == 1 ? ParseField(expression, fields[0], _seconds) : 1UL;
        var minutes = ParseField(expression, fields[offset], _minutes);
        var hours = ParseField(expression, fields[offset + 1], _hours);
        var daysOfMonth = ParseField(expression, fields[offset + 2], _daysOfMonth);
        var months = ParseField(expression, fields[offset + 3], _months);
        var daysOfWeek = ParseField(expression, fields[offset + 4], _daysOfWeek);
        if ((daysOfWeek & (1UL << 7)) != 0)
        {
            daysOfWeek = (daysOfWeek & ~(1UL << 7)) | 1UL;
        }

        var eitherDayField = fields[offset + 2][0] != '*' && fields[offset + 4][0] != '*';
        if (!eitherDayField && !AnyDateExists(daysOfMonth, months))
        {
            throw Invalid(expression, "it names no date that exists in the months it allows, so it never occurs");
        }

        return new CronFields(string.Join(" ", fields), seconds, minutes, hours, daysOfMonth, months, daysOfWeek, eitherDayField);
    }

    /// <summary>The reason an interval is refused, or null when it is valid.</summary>
    public static string? FindIntervalProblem(TimeSpan interval) =>
        interval < TimeSpan.FromSeconds(1) ? "an interval must be at least one second"
        : interval.Ticks % TimeSpan.TicksPerSecond != 0 ? "an interval must be a whole number of seconds"
        : null;

    private static TimeSpan ReadInterval(string text, string trimmed)
    {
        var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0] != IntervalPrefix)
        {
            throw new FormatException(
                $"The schedule \"{text}\" is not valid: a schedule that starts with @ is an interval such as \"{IntervalPrefix} 00:15:00\".");
        }

        if (!TimeSpan.TryParseExact(parts[1], "c", CultureInfo.InvariantCulture, out var interval))
        {
            throw new FormatException(
                $"The schedule \"{text}\" is not valid: \"{parts[1]}\" is not a TimeSpan such as 00:15:00 or 1.00:00:00.");
        }

        if (FindIntervalProblem(interval) is { } problem)
        {
            throw new FormatException($"The schedule \"{text}\" is not valid: {problem}.");
        }

        // The "c" parser reads a bare number as days and fills in short forms, so "@every 15" would be 15 days.
        var canonical = interval.ToString("c", CultureInfo.InvariantCulture);
        if (!string.Equals(canonical, parts[1], StringComparison.Ordinal))
        {
            throw new FormatException(
                $"The schedule \"{text}\" is not valid: \"{parts[1]}\" is not written in full as hh:mm:ss or d.hh:mm:ss: it would read as {canonical}.");
        }

        return interval;
    }

    private static bool AnyDateExists(ulong daysOfMonth, ulong months)
    {
        for (var month = 1; month <= 12; month++)
        {
            if (CronFields.Has(months, month) && (daysOfMonth & ((2UL << DaysInMonth(month)) - 1)) != 0)
            {
                return true;
            }
        }

        return false;
    }

    // February has 29: a day that exists only in leap years still exists.
    private static int DaysInMonth(int month) => month switch
    {
        2 => 29,
        4 or 6 or 9 or 11 => 30,
        _ => 31,
    };

    private static ulong ParseField(string expression, string text, CronField field)
    {
        var values = 0UL;
        foreach (var item in text.Split(','))
        {
            var slash = item.IndexOf('/');
            var range = slash < 0 ? item : item.Substring(0, slash);
            var step = 1;
            if (slash >= 0)
            {
                var stepText = item.Substring(slash + 1);
                if (!TryParseNumber(stepText, out step) || step < 1 || step > field.Max)
                {
                    throw Invalid(expression, $"the {field.Name} field has the step \"{stepText}\"; a step is a number from 1 to {field.Max}");
                }
            }

            int from;
            int to;
            if (range == "*")
            {
                (from, to) = (field.Min, field.Max);
            }
            else
            {
                var dash = range.IndexOf('-');
                if (dash < 0)
                {
                    from = ParseValue(expression, range, field);
                    to = slash < 0 ? from : field.Max;
                }
                else
                {
                    from = ParseValue(expression, range.Substring(0, dash), field);
                    to = ParseValue(expression, range.Substring(dash + 1), field);
                    if (from > to)
                    {
                        throw Invalid(expression, $"the {field.Name} field has the range \"{range}\", which runs backwards; ranges do not wrap around");
                    }
                }
            }

            for (var value = from; value <= to; value += step)
            {
                values |= 1UL << value;
            }
        }

        return values;
    }

    private static int ParseValue(string expression, string text, CronField field)
    {
        if (TryParseNumber(text, out var number))
        {
            if (number < field.Min || number > field.Max)
            {
                throw Invalid(expression, $"the {field.Name} field has {number}, which is outside {field.Min}-{field.Max}");
            }

            return number;
        }

        for (var index = 0; index < field.Names.Count; index++)
        {
            if (string.Equals(field.Names[index], text, StringComparison.OrdinalIgnoreCase))
            {
                return field.Min + index;
            }
        }

        var allowed = field.Names.Count == 0 ? "a number" : "a number or a name such as " + field.Names[1];
        throw Invalid(expression, $"the {field.Name} field has \"{text}\" where {allowed} is expected");
    }

    private static bool TryParseNumber(string text, out int number)
    {
        number = 0;
        return text.Length is > 0 and <= 4 &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static FormatException Invalid(string expression, string problem) =>
        new($"The cron expression \"{expression}\" is not valid: {problem}.");

    // Names stand for the values from Min on; a field with none takes numbers only.
    private sealed class CronField(string name, int min, int max, string[] names)
    {
        public string Name { get; } = name;

        public int Min { get; } = min;

        public int Max { get; } = max;

        public ReadOnlyCollection<string> Names { get; } = new(names);
    }
}
