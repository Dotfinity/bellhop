using Bellhop.Scheduling;

using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

// Europe/Berlin changes on 2026-03-29 (02:00 to 03:00 local, 01:00Z) and 2026-10-25 (03:00 back to 02:00 local,
// 01:00Z).

/// <summary>
/// The conversion of a wall-clock time in a zone to an instant, which the dashboard's Schedule for uses so that it reads
/// a time as recurring jobs do: a skipped time is the end of the gap, a repeated one its first instance.
/// </summary>
public sealed class WallClockToUtcTests
{
    [Fact]
    [Trait("Req", "REQ-321")]
    public void AnOrdinaryTime_IsTheInstantOfThatTimeInTheZone_TheSameAsTheUtcTimeOfThatInstant()
    {
        var berlin = CronSchedule.ToUtc(new DateTime(2026, 12, 24, 9, 0, 0), Berlin);
        var utc = CronSchedule.ToUtc(new DateTime(2026, 12, 24, 8, 0, 0), TimeZoneInfo.Utc);

        (berlin, utc).Should().Be((At(2026, 12, 24, 8), At(2026, 12, 24, 8)), "09:00 in Berlin and 08:00 UTC on a winter day are one instant");
        berlin.Offset.Should().Be(TimeSpan.Zero);
        CronSchedule.ToUtc(new DateTime(2026, 7, 1, 9, 0, 30), Berlin).Should().Be(At(2026, 7, 1, 7, 0, 30), "summer time is UTC+2");
    }

    [Theory]
    [Trait("Req", "REQ-321")]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Utc)]
    public void ASkippedTime_IsTheEndOfTheGap(DateTimeKind kind)
    {
        CronSchedule.ToUtc(new DateTime(2026, 3, 29, 2, 30, 0, kind), Berlin).Should().Be(At(2026, 3, 29, 1), "03:00 local, whatever the time's kind");
        CronSchedule.ToUtc(new DateTime(2026, 3, 29, 2, 0, 0), Berlin).Should().Be(At(2026, 3, 29, 1));
        CronSchedule.ToUtc(new DateTime(2026, 3, 29, 2, 59, 59), Berlin).Should().Be(At(2026, 3, 29, 1));
    }

    [Fact]
    [Trait("Req", "REQ-321")]
    public void ARepeatedTime_IsItsFirstInstance()
    {
        CronSchedule.ToUtc(new DateTime(2026, 10, 25, 2, 30, 0), Berlin).Should().Be(At(2026, 10, 25, 0, 30), "02:30 summer time comes first");
        CronSchedule.ToUtc(new DateTime(2026, 10, 25, 3, 0, 0), Berlin).Should().Be(At(2026, 10, 25, 2), "03:00 comes once, in winter time");
    }
}
