using System.Reflection;
using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

public sealed class ScheduleTimeZoneTests
{
    [Theory]
    [Trait("Req", "TECH-24")]
    [InlineData("Europe/Berlin", 1, 2)]
    [InlineData("America/New_York", -5, -4)]
    [InlineData("Etc/UTC", 0, 0)]
    public void IanaZone_IsAcceptedAndEvaluatedWithItsRules(string id, int winterOffset, int summerOffset)
    {
        var zone = ScheduleTimeZone.Resolve(TimeMode.Local, id);

        zone.Id.Should().Be(id);
        zone.GetUtcOffset(At(2026, 1, 15)).Should().Be(TimeSpan.FromHours(winterOffset));
        zone.GetUtcOffset(At(2026, 7, 15)).Should().Be(TimeSpan.FromHours(summerOffset));
        Cron.Daily(hour: 3).GetNextOccurrence(At(2026, 1, 15, 12), zone).Should().Be(At(2026, 1, 16, 3 - winterOffset));
        Cron.Daily(hour: 3).GetNextOccurrence(At(2026, 7, 15, 12), zone).Should().Be(At(2026, 7, 16, 3 - summerOffset));
    }

    [Theory]
    [Trait("Req", "TECH-24")]
    [InlineData("W. Europe Standard Time", "is not an IANA time zone id but a Windows one; use \"Europe/Berlin\" instead")]
    [InlineData("Eastern Standard Time", "is not an IANA time zone id but a Windows one; use \"America/New_York\" instead")]
    [InlineData("Tokyo Standard Time", "is not an IANA time zone id but a Windows one")]
    public void WindowsZoneId_IsRejectedOnEveryPlatform(string id, string problem)
    {
        var act = () => ScheduleTimeZone.Resolve(TimeMode.Local, id);

        act.Should().Throw<ArgumentException>().WithMessage($"\"{id}\" {problem}*").WithParameterName("timeZoneId");
    }

    [Theory]
    [Trait("Req", "TECH-24")]
    [InlineData("europe/berlin")]
    [InlineData("EUROPE/BERLIN")]
    [InlineData(" Europe/Berlin")]
    [InlineData("Europe/Berlin ")]
    [InlineData("Local")]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("../../etc/passwd")]
    [InlineData("Europe//Berlin")]
    [InlineData("Europe/./Berlin")]
    [InlineData("localtime")]
    [InlineData("posixrules")]
    [InlineData("Factory")]
    [InlineData("right/Europe/Berlin")]
    [InlineData("posix/Europe/Berlin")]
    [InlineData("CET")]
    [InlineData("GMT")]
    [InlineData("US/Eastern")]
    public void IdThatIsNotExactlyAnIanaId_IsRejected(string id)
    {
        var act = () => ScheduleTimeZone.Resolve(TimeMode.Local, id);

        act.Should().Throw<ArgumentException>().WithMessage($"\"{id}\" is not an IANA time zone id*").WithParameterName("timeZoneId");
    }

    [Theory]
    [Trait("Req", "TECH-24")]
    [InlineData("UTC")]
    [InlineData("Etc/GMT+5")]
    [InlineData("America/Argentina/Buenos_Aires")]
    [InlineData("America/Port-au-Prince")]
    [InlineData("Antarctica/DumontDUrville")]
    public void AreaLocationIdOrUtc_IsAccepted(string id)
    {
        ScheduleTimeZone.Resolve(TimeMode.Local, id).Id.Should().Be(id);
    }

    [Theory]
    [Trait("Req", "TECH-24")]
    [InlineData("Europe")]
    [InlineData("Europe/")]
    [InlineData("America/Argentina")]
    [InlineData("Etc")]
    public void IdThatNamesADirectoryOfTheZoneData_IsRejectedAsNotAZone(string id)
    {
        var act = () => ScheduleTimeZone.Resolve(TimeMode.Local, id);

        act.Should().Throw<ArgumentException>().WithMessage($"\"{id}\" is not an IANA time zone id*").WithParameterName("timeZoneId");
    }

    [Fact]
    [Trait("Req", "REQ-200")]
    public void TimeModeUtc_IsTheDefault_AndEvaluatesInUtc()
    {
        default(TimeMode).Should().Be(TimeMode.Utc);

        ScheduleTimeZone.Resolve(default, null).Should().BeSameAs(TimeZoneInfo.Utc);
    }

    [Theory]
    [Trait("Req", "REQ-200")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void LocalModeWithoutAZone_IsRejected(string? id)
    {
        var act = () => ScheduleTimeZone.Resolve(TimeMode.Local, id);

        act.Should().Throw<ArgumentException>().WithMessage("The time mode is Local, which needs an IANA time zone id*");
    }

    [Fact]
    [Trait("Req", "REQ-200")]
    public void UtcModeWithAZone_IsRejected_SoAForgottenLocalModeIsNotSilentlyUtc()
    {
        var act = () => ScheduleTimeZone.Resolve(TimeMode.Utc, "Europe/Berlin");

        act.Should().Throw<ArgumentException>().WithMessage("The time zone \"Europe/Berlin\" is given but the time mode is Utc*");
    }

    [Fact]
    [Trait("Req", "REQ-200")]
    public void UndefinedTimeMode_IsRejected()
    {
        var act = () => ScheduleTimeZone.Resolve((TimeMode)7, "Europe/Berlin");

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("timeMode");
    }

    [Fact]
    [Trait("Req", "REQ-200")]
    public void NoTimeMode_DailyAtThree_IsThreeUtcEveryDay()
    {
        var occurrences = Occurrences(Cron.Daily(hour: 3), At(2026, 3, 1, 12), 400, ScheduleTimeZone.Resolve(default, null));

        occurrences.Should().HaveCount(400).And.OnlyContain(o => o.TimeOfDay == TimeSpan.FromHours(3));
    }

    [Fact]
    [Trait("Req", "REQ-200")]
    public void LocalBerlin_DailyAtThree_IsTwoUtcInWinterAndOneUtcInSummer()
    {
        var berlin = ScheduleTimeZone.Resolve(TimeMode.Local, "Europe/Berlin");

        var occurrences = Occurrences(Cron.Daily(hour: 3), At(2026, 1, 10), 365, berlin);

        occurrences.Should().Contain(At(2026, 1, 15, 2)).And.Contain(At(2026, 7, 15, 1)).And.Contain(At(2026, 12, 15, 2));
        occurrences.Should().OnlyContain(o => LocalTime(o, berlin).TimeOfDay == TimeSpan.FromHours(3));
    }

    // With no TimeProvider to read, the zone a node's TimeProvider reports cannot change an instant; the machine's
    // own zone could only get in through the APIs the next test bans.
    [Fact]
    [Trait("Req", "REQ-200")]
    public void ScheduleEvaluation_IsGivenNoTimeProvider()
    {
        MethodInfo[] evaluation =
        [
            typeof(ISchedule).GetMethod(nameof(ISchedule.GetNextOccurrence))!,
            typeof(Schedule).GetMethod(nameof(Schedule.NextOccurrence), BindingFlags.NonPublic | BindingFlags.Static)!,
            typeof(ScheduleTimeZone).GetMethod(nameof(ScheduleTimeZone.Resolve))!,
        ];

        evaluation.SelectMany(method => method.GetParameters()).Should()
            .NotContain(parameter => typeof(TimeProvider).IsAssignableFrom(parameter.ParameterType));
    }

    [Fact]
    [Trait("Req", "REQ-200")]
    public void CoreAssembly_NeverReadsTheMachinesLocalZoneOrClock()
    {
        string[] banned =
        [
            "System.TimeZoneInfo.get_Local",
            "System.TimeZoneInfo.ConvertTimeToUtc",
            "System.DateTime.get_Now",
            "System.DateTime.get_Today",
            "System.DateTime.get_UtcNow",
            "System.DateTime.ToLocalTime",
            "System.DateTime.ToUniversalTime",
            "System.DateTimeOffset.get_Now",
            "System.DateTimeOffset.get_UtcNow",
            "System.DateTimeOffset.get_LocalDateTime",
            "System.DateTimeOffset.ToLocalTime",
            "System.DateTimeOffset.op_Implicit",
            "System.TimeProvider.get_LocalTimeZone",
            "System.TimeProvider.GetLocalNow",
        ];

        // Each of these reads a DateTime of unspecified or local kind in the machine's own zone.
        string[] bannedOverloads =
        [
            "System.DateTimeOffset..ctor(System.DateTime)",
            "System.DateTimeOffset..ctor(System.DateTime, System.TimeSpan)",
            "System.TimeZoneInfo.ConvertTime(System.DateTime, System.TimeZoneInfo)",
            "System.TimeZoneInfo.ConvertTimeBySystemTimeZoneId(System.DateTime, System.String)",
        ];

        var referenced = CoreAssembly.ReferencedMembers();
        var overloads = CoreAssembly.ReferencedMethodSignatures();

        referenced.Should().Contain("System.TimeZoneInfo.GetUtcOffset", "the scan sees the zone calls schedules make");
        overloads.Should().Contain("System.DateTimeOffset..ctor(System.Int64, System.TimeSpan)", "the scan sees the constructors schedules call");
        referenced.Should().NotIntersectWith(banned);
        overloads.Should().NotIntersectWith(bannedOverloads);
    }
}
