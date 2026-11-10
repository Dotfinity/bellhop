using System.Globalization;
using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

public sealed class CronScheduleTests
{
    [Fact]
    [Trait("Req", "TECH-23")]
    public void FiveFieldExpression_OccursAtSecondZeroOfEachMatchingMinute()
    {
        var schedule = Schedule.Parse("30 3 * * *");

        Occurrences(schedule, At(2026, 1, 1), 3).Should().Equal(
            At(2026, 1, 1, 3, 30), At(2026, 1, 2, 3, 30), At(2026, 1, 3, 3, 30));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void SixFieldExpression_HasTheSecondsFieldFirst()
    {
        Occurrences(Schedule.Parse("15 30 3 * * *"), At(2026, 1, 1), 2).Should().Equal(
            At(2026, 1, 1, 3, 30, 15), At(2026, 1, 2, 3, 30, 15));
        Occurrences(Schedule.Parse("*/20 * * * * *"), At(2026, 1, 1), 4).Should().Equal(
            At(2026, 1, 1, 0, 0, 20), At(2026, 1, 1, 0, 0, 40), At(2026, 1, 1, 0, 1, 0), At(2026, 1, 1, 0, 1, 20));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void NextOccurrence_IsStrictlyAfterTheGivenInstant()
    {
        var schedule = Cron.Daily(hour: 3);

        schedule.GetNextOccurrence(At(2026, 1, 1, 3), TimeZoneInfo.Utc).Should().Be(At(2026, 1, 2, 3));
        schedule.GetNextOccurrence(At(2026, 1, 1, 3).AddTicks(-1), TimeZoneInfo.Utc).Should().Be(At(2026, 1, 1, 3));
        schedule.GetNextOccurrence(At(2026, 1, 1, 3).AddTicks(1), TimeZoneInfo.Utc).Should().Be(At(2026, 1, 2, 3));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void Occurrence_IsInUtcWhateverTheOffsetOfAfter()
    {
        var after = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.FromHours(9));

        var next = Cron.Daily(hour: 3).GetNextOccurrence(after, TimeZoneInfo.Utc);

        next.Should().Be(At(2026, 1, 1, 3));
        next!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [Trait("Req", "TECH-23")]
    [InlineData("0 9 * * MON-FRI", "2026-01-01T09:00:00Z", "2026-01-02T09:00:00Z", "2026-01-05T09:00:00Z")]
    [InlineData("0 0 * * 0", "2026-01-04T00:00:00Z", "2026-01-11T00:00:00Z", "2026-01-18T00:00:00Z")]
    [InlineData("0 0 * * 7", "2026-01-04T00:00:00Z", "2026-01-11T00:00:00Z", "2026-01-18T00:00:00Z")]
    [InlineData("0 0 * * sun", "2026-01-04T00:00:00Z", "2026-01-11T00:00:00Z", "2026-01-18T00:00:00Z")]
    [InlineData("0 0 * * 5-7", "2026-01-02T00:00:00Z", "2026-01-03T00:00:00Z", "2026-01-04T00:00:00Z")]
    [InlineData("0 0 1,15 * *", "2026-01-15T00:00:00Z", "2026-02-01T00:00:00Z", "2026-02-15T00:00:00Z")]
    [InlineData("0 0 13 * FRI", "2026-01-02T00:00:00Z", "2026-01-09T00:00:00Z", "2026-01-13T00:00:00Z")]
    [InlineData("0 0 */2 * FRI", "2026-01-09T00:00:00Z", "2026-01-23T00:00:00Z", "2026-02-13T00:00:00Z")]
    [InlineData("0 12 1 jan,JUL *", "2026-01-01T12:00:00Z", "2026-07-01T12:00:00Z", "2027-01-01T12:00:00Z")]
    [InlineData("5/20 * * * *", "2026-01-01T00:05:00Z", "2026-01-01T00:25:00Z", "2026-01-01T00:45:00Z")]
    [InlineData("10-12 * * * *", "2026-01-01T00:10:00Z", "2026-01-01T00:11:00Z", "2026-01-01T00:12:00Z")]
    [InlineData("0 0-12/6 * * *", "2026-01-01T06:00:00Z", "2026-01-01T12:00:00Z", "2026-01-02T00:00:00Z")]
    [InlineData("0 0 29 2 *", "2028-02-29T00:00:00Z", "2032-02-29T00:00:00Z", "2036-02-29T00:00:00Z")]
    [InlineData("0 0 31 * *", "2026-01-31T00:00:00Z", "2026-03-31T00:00:00Z", "2026-05-31T00:00:00Z")]
    public void Dialect_GivesTheExpectedOccurrences(string expression, params string[] expected)
    {
        var after = At(2026, 1, 1, 0, 0, 30);

        Occurrences(Schedule.Parse(expression), after, expected.Length).Should().Equal(
            expected.Select(e => DateTimeOffset.Parse(e, CultureInfo.InvariantCulture)));
    }

    [Theory]
    [Trait("Req", "TECH-23")]
    [InlineData("0 3 * *", "it has 4 fields; a cron expression has 5")]
    [InlineData("0 0 3 * * * *", "it has 7 fields")]
    [InlineData("", "it has 0 fields")]
    [InlineData("60 * * * *", "the minute field has 60, which is outside 0-59")]
    [InlineData("* 24 * * *", "the hour field has 24, which is outside 0-23")]
    [InlineData("* * 0 * *", "the day-of-month field has 0, which is outside 1-31")]
    [InlineData("* * * 13 *", "the month field has 13, which is outside 1-12")]
    [InlineData("* * * * 8", "the day-of-week field has 8, which is outside 0-7")]
    [InlineData("60 * * * * *", "the second field has 60")]
    [InlineData("5-1 * * * *", "the range \"5-1\", which runs backwards")]
    [InlineData("FRI-MON * * * *", "the minute field has \"FRI\" where a number is expected")]
    [InlineData("* * * * FRI-MON", "the range \"FRI-MON\", which runs backwards")]
    [InlineData("*/0 * * * *", "the step \"0\"")]
    [InlineData("*/60 * * * *", "the step \"60\"; a step is a number from 1 to 59")]
    [InlineData("*/x * * * *", "the step \"x\"")]
    [InlineData("* * * FOO *", "\"FOO\" where a number or a name such as FEB is expected")]
    [InlineData("1,,2 * * * *", "the minute field has \"\" where a number is expected")]
    [InlineData("-1 * * * *", "the minute field has \"\" where a number is expected")]
    [InlineData("1-2-3 * * * *", "\"2-3\" where a number is expected")]
    [InlineData("+1 * * * *", "\"+1\" where a number is expected")]
    [InlineData("00001 * * * *", "\"00001\" where a number is expected")]
    [InlineData("? * * * *", "\"?\" where a number is expected")]
    [InlineData("0 0 L * *", "\"L\" where a number is expected")]
    [InlineData("0 0 30 2 *", "it names no date that exists in the months it allows, so it never occurs")]
    [InlineData("0 0 31 4,6,9,11 *", "so it never occurs")]
    [InlineData("@daily", "a schedule that starts with @ is an interval such as \"@every 00:15:00\"")]
    [InlineData("@every", "a schedule that starts with @ is an interval")]
    [InlineData("@every 1h", "\"1h\" is not a TimeSpan")]
    [InlineData("@every 00:00:00", "an interval must be at least one second")]
    [InlineData("@every -00:01:00", "an interval must be at least one second")]
    [InlineData("@every 00:00:01.5", "an interval must be a whole number of seconds")]
    [InlineData("@every 15", "\"15\" is not written in full as hh:mm:ss or d.hh:mm:ss: it would read as 15.00:00:00")]
    [InlineData("@every 00:15", "\"00:15\" is not written in full as hh:mm:ss or d.hh:mm:ss: it would read as 00:15:00")]
    [InlineData("@every 1:2:3", "it would read as 01:02:03")]
    [InlineData("@every 0.00:15:00", "it would read as 00:15:00")]
    [InlineData("@every 00:15:00.0000000", "it would read as 00:15:00")]
    public void TextThatIsNotASchedule_IsRejectedSayingWhatIsWrong(string text, string problem)
    {
        var act = () => Schedule.Parse(text);

        act.Should().Throw<FormatException>().WithMessage($"*\"{text.Trim()}\" is not valid: *{problem}*");
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void NullText_IsRejected()
    {
        FluentActions.Invoking(() => Schedule.Parse(null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => CronSchedule.Parse(null!)).Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [Trait("Req", "TECH-23")]
    [InlineData(" 0\t3  * * * ", "0 3 * * *")]
    [InlineData("0 0 * * mon-fri", "0 0 * * mon-fri")]
    [InlineData("15 30 3 * * *", "15 30 3 * * *")]
    [InlineData("@every 00:15:00", "@every 00:15:00")]
    [InlineData(" @every   1.00:00:00 ", "@every 1.00:00:00")]
    public void TextForm_RoundTrips(string text, string canonical)
    {
        var schedule = Schedule.Parse(text);

        schedule.ToString().Should().Be(canonical);
        Schedule.Parse(canonical).ToString().Should().Be(canonical);
        Occurrences(Schedule.Parse(canonical), At(2026, 1, 1), 5).Should().Equal(Occurrences(schedule, At(2026, 1, 1), 5));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    [Trait("Req", "REQ-200")]
    public void CronDailyAtThree_GivesThreeOClockUtcEveryDay()
    {
        var occurrences = Occurrences(Cron.Daily(hour: 3), At(2026, 1, 1), 730);

        occurrences.Should().OnlyContain(o => o.TimeOfDay == TimeSpan.FromHours(3) && o.Offset == TimeSpan.Zero);
        occurrences.Zip(occurrences.Skip(1), (a, b) => b - a).Should().OnlyContain(d => d == TimeSpan.FromDays(1));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void CronHelpers_GiveReadableExpressions()
    {
        Cron.Daily(hour: 3).Expression.Should().Be("0 3 * * *");
        Cron.Daily().Expression.Should().Be("0 0 * * *");
        Cron.Daily(23, 59).Expression.Should().Be("59 23 * * *");
        Cron.Minutely().Expression.Should().Be("* * * * *");
        Cron.Hourly(minute: 15).Expression.Should().Be("15 * * * *");
        Cron.Weekly(DayOfWeek.Monday, 9, 30).Expression.Should().Be("30 9 * * 1");
        Cron.Monthly(day: 31, hour: 23, minute: 59).Expression.Should().Be("59 23 31 * *");

        Occurrences(Cron.Weekly(DayOfWeek.Monday, 9, 30), At(2026, 1, 1), 2).Should().Equal(At(2026, 1, 5, 9, 30), At(2026, 1, 12, 9, 30));
        Occurrences(Cron.Monthly(day: 31), At(2026, 1, 1), 2).Should().Equal(At(2026, 1, 31), At(2026, 3, 31));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void CronHelpers_RejectValuesOutsideTheirRange()
    {
        FluentActions.Invoking(() => Cron.Daily(hour: 24)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("hour");
        FluentActions.Invoking(() => Cron.Daily(hour: -1)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("hour");
        FluentActions.Invoking(() => Cron.Daily(minute: 60)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minute");
        FluentActions.Invoking(() => Cron.Hourly(minute: -1)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minute");
        FluentActions.Invoking(() => Cron.Weekly((DayOfWeek)7)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("dayOfWeek");
        FluentActions.Invoking(() => Cron.Monthly(day: 0)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("day");
        FluentActions.Invoking(() => Cron.Monthly(day: 32)).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("day");
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    [Trait("Req", "INV-208")]
    public void Every_GivesAFixedInterval()
    {
        var schedule = Schedule.Every(TimeSpan.FromMinutes(15));

        schedule.Interval.Should().Be(TimeSpan.FromMinutes(15));
        schedule.ToString().Should().Be("@every 00:15:00");
        Occurrences(schedule, At(2026, 1, 1, 10, 7), 3).Should().Equal(
            At(2026, 1, 1, 10, 15), At(2026, 1, 1, 10, 30), At(2026, 1, 1, 10, 45));
        Occurrences(Schedule.Parse("@every 00:15:00"), At(2026, 1, 1, 10, 7), 3).Should().Equal(Occurrences(schedule, At(2026, 1, 1, 10, 7), 3));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void Every_IsAnchoredToAFixedGrid_NotToWhenItIsEvaluated()
    {
        var schedule = Schedule.Every(TimeSpan.FromHours(1));

        schedule.GetNextOccurrence(At(2026, 1, 1, 10, 0, 1), TimeZoneInfo.Utc).Should().Be(At(2026, 1, 1, 11));
        schedule.GetNextOccurrence(At(2026, 1, 1, 10, 59, 59), TimeZoneInfo.Utc).Should().Be(At(2026, 1, 1, 11));
        schedule.GetNextOccurrence(At(2026, 1, 1, 11), TimeZoneInfo.Utc).Should().Be(At(2026, 1, 1, 12));
        schedule.GetNextOccurrence(At(1969, 12, 31, 22, 30), TimeZoneInfo.Utc).Should().Be(At(1969, 12, 31, 23));
    }

    [Theory]
    [Trait("Req", "TECH-23")]
    [InlineData(0L)]
    [InlineData(-10_000_000L)]
    [InlineData(5_000_000L)]
    [InlineData(15_000_000L)]
    public void Every_RejectsAnIntervalThatIsNotAWholePositiveNumberOfSeconds(long ticks)
    {
        var act = () => Schedule.Every(TimeSpan.FromTicks(ticks));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("interval");
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void Schedules_EndWithNull_WhenTheNextOccurrenceIsBeyondTheLastRepresentableInstant()
    {
        var huge = Schedule.Every(TimeSpan.FromDays(1_000_000));
        huge.GetNextOccurrence(At(2026, 1, 1), TimeZoneInfo.Utc).Should().Be(DateTimeOffset.UnixEpoch.AddDays(1_000_000));
        huge.GetNextOccurrence(At(7500, 1, 1), TimeZoneInfo.Utc).Should().BeNull();

        var lastHour = DateTimeOffset.MaxValue.AddHours(-1);
        Cron.Daily(hour: 3).GetNextOccurrence(lastHour, TimeZoneInfo.Utc).Should().BeNull();
        Cron.Daily(hour: 3).GetNextOccurrence(lastHour, Berlin).Should().BeNull();
        Schedule.Every(TimeSpan.FromHours(2)).GetNextOccurrence(lastHour, TimeZoneInfo.Utc).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void Schedules_EvaluateFromTheFirstRepresentableInstant()
    {
        Cron.Daily(hour: 3).GetNextOccurrence(DateTimeOffset.MinValue, TimeZoneInfo.Utc).Should().Be(At(1, 1, 1, 3));
        Cron.Daily(hour: 3).GetNextOccurrence(DateTimeOffset.MinValue, NewYork).Should().BeAfter(DateTimeOffset.MinValue);
        Schedule.Every(TimeSpan.FromHours(1)).GetNextOccurrence(DateTimeOffset.MinValue, TimeZoneInfo.Utc).Should().Be(At(1, 1, 1, 1));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void RareDays_AreFoundManyYearsAhead()
    {
        // 2100 is not a leap year.
        Schedule.Parse("0 0 29 2 *").GetNextOccurrence(At(2097, 1, 1), TimeZoneInfo.Utc).Should().Be(At(2104, 2, 29));
        // The day-of-week field starts with *, so a day must match both fields: a 29 February that is a Sunday.
        Schedule.Parse("0 0 29 2 */7").GetNextOccurrence(At(2089, 1, 1), TimeZoneInfo.Utc).Should().Be(At(2128, 2, 29));
    }

    [Fact]
    [Trait("Req", "TECH-23")]
    public void Evaluation_RejectsANullZone()
    {
        FluentActions.Invoking(() => Cron.Daily().GetNextOccurrence(At(2026, 1, 1), null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => Schedule.Every(TimeSpan.FromHours(1)).GetNextOccurrence(At(2026, 1, 1), null!)).Should().Throw<ArgumentNullException>();
    }
}
