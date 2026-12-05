using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A recurring job's validity window: the instants of its schedule from ActiveFrom to ActiveUntil, both included, and
/// what makes a window one the options and the stores accept.
/// </summary>
public sealed class ValidityWindowTests
{
    private static readonly DateTimeOffset _ten = At(2026, 12, 1, 10);

    [Fact]
    [Trait("Req", "INV-202")]
    public void AWindowWithNoBound_IsTheScheduleItself()
    {
        var schedule = Cron.Hourly();

        ValidityWindow.Apply(schedule, null, null).Should().BeSameAs(schedule);
    }

    [Theory]
    [Trait("Req", "INV-202")]
    [InlineData(0, 10)]
    [InlineData(1, 11)]
    [InlineData(-1, 10)]
    public void BeforeTheWindow_TheNextOccurrenceIsTheFirstInstantFromActiveFrom_WhichIsIncluded(int fromSeconds, int expectedHour)
    {
        var window = ValidityWindow.Apply(Cron.Hourly(), _ten.AddSeconds(fromSeconds), null);

        window.GetNextOccurrence(At(2026, 12, 1, 7, 30), TimeZoneInfo.Utc).Should().Be(At(2026, 12, 1, expectedHour));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    public void AtActiveFromItself_TheNextOccurrenceIsTheOneAfter_AsAnyScheduleCountsStrictlyAfter()
    {
        var window = ValidityWindow.Apply(Cron.Hourly(), _ten, null);

        window.GetNextOccurrence(_ten, TimeZoneInfo.Utc).Should().Be(_ten.AddHours(1));
        window.GetNextOccurrence(_ten.AddTicks(-1), TimeZoneInfo.Utc).Should().Be(_ten, "one tick before the bound, the bound is next");
    }

    [Theory]
    [Trait("Req", "INV-202")]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public void ActiveUntil_IsIncluded_AndNothingAfterItIsAnOccurrence(int untilSeconds, bool lastIncluded)
    {
        var window = ValidityWindow.Apply(Cron.Hourly(), null, At(2026, 12, 1, 12).AddSeconds(untilSeconds));

        window.GetNextOccurrence(At(2026, 12, 1, 11), TimeZoneInfo.Utc).Should().Be(lastIncluded ? At(2026, 12, 1, 12) : null);
        window.GetNextOccurrence(At(2026, 12, 1, 12), TimeZoneInfo.Utc).Should().BeNull("the window has ended");
        window.GetNextOccurrence(At(2027, 1, 1), TimeZoneInfo.Utc).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "INV-202")]
    [InlineData(0, 1)]
    [InlineData(30, 0)]
    public void AWindowOfOneInstant_HasThatOccurrenceOnlyWhenTheInstantIsOnTheSchedule(int minute, int expected)
    {
        var bound = _ten.AddMinutes(minute);
        var window = ValidityWindow.Apply(Cron.Hourly(), bound, bound);

        Occurrences(window, At(2026, 11, 1), 10).Should().HaveCount(expected);
    }

    [Fact]
    [Trait("Req", "INV-202")]
    public void BoundsAreInstants_SoAnOffsetChangesNothingButHowTheyAreWritten()
    {
        var berlin = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.FromHours(1));
        var window = ValidityWindow.Apply(Cron.Hourly(), berlin, berlin.AddHours(2));

        Occurrences(window, At(2026, 11, 1), 10).Should().Equal(At(2026, 12, 1, 10), At(2026, 12, 1, 11), At(2026, 12, 1, 12));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    public void ALocalSchedule_IsLimitedByTheInstantsOfItsZone()
    {
        // 03:00 in Berlin is 02:00 UTC in December: a window from 02:00 UTC includes it, one from 02:00:01 does not.
        var window = ValidityWindow.Apply(Cron.Daily(3), At(2026, 12, 2, 2), At(2026, 12, 3, 2));
        var later = ValidityWindow.Apply(Cron.Daily(3), At(2026, 12, 2, 2, 0, 1), At(2026, 12, 3, 2));

        Occurrences(window, At(2026, 12, 1), 10, Berlin).Should().Equal(At(2026, 12, 2, 2), At(2026, 12, 3, 2));
        Occurrences(later, At(2026, 12, 1), 10, Berlin).Should().Equal(At(2026, 12, 3, 2));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    public void TheWindowedScheduleIsWrittenAsTheScheduleAlone()
    {
        ValidityWindow.Apply(Cron.Daily(3), _ten, _ten.AddDays(1)).ToString().Should().Be("0 3 * * *");
    }

    [Fact]
    [Trait("Req", "INV-202")]
    public void ForRandomSchedulesAndWindows_TheOccurrencesAreExactlyTheSchedulesOnesWithinTheWindow()
    {
        string[] schedules = ["*/7 * * * *", "0 * * * *", "30 2 * * *", "15 */3 * * 1-5", "@every 00:20:00", "@every 01:30:00", "0 0 1 * *"];
        RandomCases.ForAll(300, random =>
        {
            var schedule = Schedule.Parse(random.Pick(schedules));
            var start = At(2026, 1, 1).AddSeconds(random.Next(0, 3600 * 24 * 40));
            DateTimeOffset? from = random.Next(4) == 0 ? null : start.AddSeconds(random.Next(-3600 * 24 * 3, 3600 * 24 * 5));
            DateTimeOffset? until = random.Next(4) == 0 ? null : (from ?? start).AddSeconds(random.Next(0, 3600 * 24 * 10));
            var window = ValidityWindow.Apply(schedule, from, until);
            var end = start.AddDays(20);

            var expected = OccurrencesBetween(schedule, TimeZoneInfo.Utc, start, end)
                .Where(o => (from is null || o >= from) && (until is null || o <= until));

            OccurrencesBetween(window, TimeZoneInfo.Utc, start, end).Should().Equal(expected, $"\"{schedule}\" from {from:O} until {until:O}");
        });
    }

    public static TheoryData<string, DateTimeOffset?, DateTimeOffset?, string> InvalidWindows => new()
    {
        { "a start within a second", _ten.AddMilliseconds(1), null, "ActiveFrom" },
        { "an end within a second", null, _ten.AddTicks(1), "ActiveUntil" },
        { "an end before the start", _ten, _ten.AddSeconds(-1), "is before the ActiveFrom" },
        { "an end before the start, written in other offsets", _ten.ToOffset(TimeSpan.FromHours(5)), _ten.AddHours(-1).ToOffset(TimeSpan.FromHours(-8)), "is before the ActiveFrom" },
    };

    [Theory]
    [Trait("Req", "INV-202")]
    [MemberData(nameof(InvalidWindows))]
    public void Options_WithAWindowThatIsNotWholeSecondsOrEndsBeforeItStarts_AreRejected_SayingWhichBound(
        string window, DateTimeOffset? from, DateTimeOffset? until, string problem)
    {
        var options = new RecurringJobOptions { ActiveFrom = from, ActiveUntil = until };

        var act = () => options.Validate();

        act.Should().Throw<ArgumentException>(window).Which.Message.Should().Contain(problem);
        ValidityWindow.FindProblem(from, until).Should().Contain(problem);
    }

    public static TheoryData<DateTimeOffset?, DateTimeOffset?> ValidWindows => new()
    {
        { null, null },
        { _ten, null },
        { null, _ten },
        { _ten, _ten },
        { _ten.ToOffset(TimeSpan.FromHours(2)), _ten.AddSeconds(1).ToOffset(TimeSpan.FromHours(-5)) },
    };

    [Theory]
    [Trait("Req", "INV-202")]
    [MemberData(nameof(ValidWindows))]
    public void Options_WithAWindowOfWholeSecondsThatDoesNotEndBeforeItStarts_OrWithOneBoundOrNone_AreAccepted(DateTimeOffset? from, DateTimeOffset? until)
    {
        var options = new RecurringJobOptions { ActiveFrom = from, ActiveUntil = until };

        options.Validate().Should().Be(TimeZoneInfo.Utc);
        ValidityWindow.FindProblem(from, until).Should().BeNull();
    }
}
