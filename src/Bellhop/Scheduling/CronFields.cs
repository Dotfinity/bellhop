namespace Bellhop.Scheduling;

/// <summary>
/// A cron expression as <see cref="ScheduleSyntax"/> reads it: each field as a set of values, bit n standing for the
/// value n.
/// </summary>
internal sealed class CronFields(
    string expression, ulong seconds, ulong minutes, ulong hours, ulong daysOfMonth, ulong months, ulong daysOfWeek, bool eitherDayField)
{
    /// <summary>The expression, with its fields separated by single spaces.</summary>
    public string Expression { get; } = expression;

    /// <summary>Second 0 alone when the expression has five fields.</summary>
    public ulong Seconds { get; } = seconds;

    public ulong Minutes { get; } = minutes;

    public ulong Hours { get; } = hours;

    public ulong DaysOfMonth { get; } = daysOfMonth;

    public ulong Months { get; } = months;

    /// <summary>Sunday is 0 only: a 7 in the expression is folded into it.</summary>
    public ulong DaysOfWeek { get; } = daysOfWeek;

    /// <summary>
    /// Whether a day matches when either day field does, as in crontab when both start with something other than *;
    /// otherwise a day must match both.
    /// </summary>
    public bool EitherDayField { get; } = eitherDayField;

    public static bool Has(ulong values, int value) => (values & (1UL << value)) != 0;
}
