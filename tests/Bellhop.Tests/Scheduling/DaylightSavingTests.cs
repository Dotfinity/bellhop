using Bellhop.Scheduling;

using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

// Europe/Berlin changes on 2026-03-29 (02:00 to 03:00 local, 01:00Z) and 2026-10-25 (03:00 back to 02:00 local,
// 01:00Z); America/New_York on 2026-03-08 (02:00 to 03:00 local, 07:00Z). The dates are the same in every tz
// database version and in Windows' zone data.
public sealed class DaylightSavingTests
{
    private static readonly string[] _intervalZones =
        ["Etc/UTC", "Europe/Berlin", "America/New_York", "Australia/Lord_Howe", "Asia/Kolkata"];

    [Fact]
    [Trait("Req", "REQ-228")]
    public void SkippedTime_OccursOnceAtTheEndOfTheGap_AndTheNextDayAsUsual()
    {
        var schedule = Schedule.Parse("30 2 * * *");

        var occurrences = Occurrences(schedule, At(2026, 3, 27, 12), 3, Berlin);

        occurrences.Should().Equal(At(2026, 3, 28, 1, 30), At(2026, 3, 29, 1), At(2026, 3, 30, 0, 30));
        LocalTime(occurrences[1], Berlin).Should().Be(new DateTime(2026, 3, 29, 3, 0, 0));
        LocalTime(occurrences[2], Berlin).Should().Be(new DateTime(2026, 3, 30, 2, 30, 0));
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    public void SkippedTime_InNewYork_OccursOnceAtTheEndOfTheGap()
    {
        Occurrences(Schedule.Parse("30 2 * * *"), At(2026, 3, 7, 12), 2, NewYork).Should().Equal(
            At(2026, 3, 8, 7), At(2026, 3, 9, 6, 30));
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    public void SkippedTimeWithSeconds_OccursAtTheFirstWholeSecondAfterTheGap()
    {
        Occurrences(Schedule.Parse("30 45 2 * * *"), At(2026, 3, 28, 12), 2, Berlin).Should().Equal(
            At(2026, 3, 29, 1), At(2026, 3, 30, 0, 45, 30));
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    public void SeveralNamedTimesInOneGap_GiveOneOccurrence()
    {
        Occurrences(Schedule.Parse("0,15,30,45 2 * * *"), At(2026, 3, 28, 12), 2, Berlin).Should().Equal(
            At(2026, 3, 29, 1), At(2026, 3, 30, 0));
        Occurrences(Schedule.Parse("* 2 * * *"), At(2026, 3, 28, 12), 2, Berlin).Should().Equal(
            At(2026, 3, 29, 1), At(2026, 3, 30, 0));
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    public void HourlyCron_OverTheSpringChange_RunsTheSkippedHourOnceWithThreeOClock()
    {
        Occurrences(Schedule.Parse("0 * * * *"), At(2026, 3, 28, 23, 30), 3, Berlin).Should().Equal(
            At(2026, 3, 29, 0), At(2026, 3, 29, 1), At(2026, 3, 29, 2));
    }

    [Fact]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-200")]
    public void SkippedLocalTime_InUtcMode_IsAnOrdinaryDay()
    {
        Occurrences(Schedule.Parse("30 2 * * *"), At(2026, 3, 28, 12), 2, TimeZoneInfo.Utc).Should().Equal(
            At(2026, 3, 29, 2, 30), At(2026, 3, 30, 2, 30));
    }

    [Fact]
    [Trait("Req", "REQ-229")]
    public void RepeatedTime_OccursOnceAtItsFirstInstance()
    {
        var occurrences = Occurrences(Schedule.Parse("30 2 * * *"), At(2026, 10, 24, 12), 2, Berlin);

        occurrences.Should().Equal(At(2026, 10, 25, 0, 30), At(2026, 10, 26, 1, 30));
        occurrences.Should().NotContain(At(2026, 10, 25, 1, 30), "02:30 winter time is the second instance");
    }

    [Fact]
    [Trait("Req", "REQ-229")]
    public void RepeatedTime_FromInsideTheSecondInstance_IsNotRunAgain()
    {
        var duringSecondPass = At(2026, 10, 25, 1, 15);

        Schedule.Parse("30 2 * * *").GetNextOccurrence(duringSecondPass, Berlin).Should().Be(At(2026, 10, 26, 1, 30));
    }

    [Fact]
    [Trait("Req", "REQ-229")]
    [Trait("Req", "INV-208")]
    public void HourlyCron_RunsTheRepeatedHourOnce_ButAnHourlyIntervalRunsItTwice()
    {
        var cron = Occurrences(Schedule.Parse("0 * * * *"), At(2026, 10, 24, 23, 30), 2, Berlin);
        var interval = Occurrences(Schedule.Every(TimeSpan.FromHours(1)), At(2026, 10, 24, 23, 30), 3, Berlin);

        cron.Should().Equal(At(2026, 10, 25, 0), At(2026, 10, 25, 2));
        (cron[1] - cron[0]).Should().Be(TimeSpan.FromHours(2));
        interval.Should().Equal(At(2026, 10, 25, 0), At(2026, 10, 25, 1), At(2026, 10, 25, 2));
        LocalTime(interval[0], Berlin).Should().Be(new DateTime(2026, 10, 25, 2, 0, 0));
        LocalTime(interval[1], Berlin).Should().Be(new DateTime(2026, 10, 25, 2, 0, 0));
    }

    [Fact]
    [Trait("Req", "REQ-229")]
    [Trait("Req", "REQ-200")]
    public void RepeatedLocalTime_InUtcMode_MovesOrDropsNothing()
    {
        var occurrences = Occurrences(Schedule.Parse("0 * * * *"), At(2026, 10, 24, 23, 30), 24, TimeZoneInfo.Utc);

        occurrences.Should().Equal(Enumerable.Range(0, 24).Select(h => At(2026, 10, 25, h)));
    }

    [Fact]
    [Trait("Req", "INV-208")]
    public void Interval_GivesTheSameInstantsWhicheverZoneItIsGiven()
    {
        var schedule = Schedule.Every(TimeSpan.FromMinutes(90));
        var after = At(2026, 10, 24, 20, 17);
        var zones = _intervalZones.Select(ScheduleTimeZone.FindIanaZone).Append(TimeZoneInfo.Utc);

        var expected = Occurrences(schedule, after, 20);

        zones.Should().AllSatisfy(zone => Occurrences(schedule, after, 20, zone).Should().Equal(expected));
    }
}
