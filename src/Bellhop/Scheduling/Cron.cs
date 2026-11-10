using System.Globalization;

namespace Bellhop.Scheduling;

/// <summary>Readable cron schedules, such as <c>Cron.Daily(hour: 3)</c> for 03:00 every day.</summary>
/// <remarks>The times are read on the recurring job's clock: UTC unless the job is in <see cref="TimeMode.Local"/> mode.</remarks>
public static class Cron
{
    /// <summary>Every minute, at second 0: <c>* * * * *</c>.</summary>
    /// <returns>The schedule.</returns>
    public static CronSchedule Minutely() => CronSchedule.Parse("* * * * *");

    /// <summary>Every hour, at the given minute.</summary>
    /// <param name="minute">The minute, 0 to 59.</param>
    /// <returns>The schedule.</returns>
    public static CronSchedule Hourly(int minute = 0)
    {
        CheckRange(minute, 0, 59, nameof(minute));
        return Build(minute, "*", "*", "*");
    }

    /// <summary>Every day, at the given time.</summary>
    /// <param name="hour">The hour, 0 to 23.</param>
    /// <param name="minute">The minute, 0 to 59.</param>
    /// <returns>The schedule.</returns>
    public static CronSchedule Daily(int hour = 0, int minute = 0)
    {
        CheckRange(hour, 0, 23, nameof(hour));
        CheckRange(minute, 0, 59, nameof(minute));
        return Build(minute, Format(hour), "*", "*");
    }

    /// <summary>Every week, on the given day at the given time.</summary>
    /// <param name="dayOfWeek">The day of the week.</param>
    /// <param name="hour">The hour, 0 to 23.</param>
    /// <param name="minute">The minute, 0 to 59.</param>
    /// <returns>The schedule.</returns>
    public static CronSchedule Weekly(DayOfWeek dayOfWeek = DayOfWeek.Sunday, int hour = 0, int minute = 0)
    {
        if (!Enum.IsDefined(dayOfWeek))
        {
            throw new ArgumentOutOfRangeException(nameof(dayOfWeek), dayOfWeek, "The day of the week is not defined.");
        }

        CheckRange(hour, 0, 23, nameof(hour));
        CheckRange(minute, 0, 59, nameof(minute));
        return Build(minute, Format(hour), "*", Format((int)dayOfWeek));
    }

    /// <summary>Every month, on the given day at the given time. Months without that day are skipped.</summary>
    /// <param name="day">The day of the month, 1 to 31.</param>
    /// <param name="hour">The hour, 0 to 23.</param>
    /// <param name="minute">The minute, 0 to 59.</param>
    /// <returns>The schedule.</returns>
    public static CronSchedule Monthly(int day = 1, int hour = 0, int minute = 0)
    {
        CheckRange(day, 1, 31, nameof(day));
        CheckRange(hour, 0, 23, nameof(hour));
        CheckRange(minute, 0, 59, nameof(minute));
        return Build(minute, Format(hour), Format(day), "*");
    }

    private static CronSchedule Build(int minute, string hour, string dayOfMonth, string dayOfWeek) =>
        CronSchedule.Parse($"{Format(minute)} {hour} {dayOfMonth} * {dayOfWeek}");

    private static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void CheckRange(int value, int min, int max, string parameterName)
    {
        if (value < min || value > max)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, $"The value must be from {min} to {max}.");
        }
    }
}
