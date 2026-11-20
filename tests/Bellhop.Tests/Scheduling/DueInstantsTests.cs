using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// How a trigger judges a job's due instants at a store time: which are due, which late, which it keeps, and the time
/// from which that judgement no longer holds.
/// </summary>
public sealed class DueInstantsTests
{
    private static readonly ISchedule Hourly = Schedule.Parse("0 * * * *");
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset Two = At(2026, 11, 10, 2);

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [InlineData(0, false)]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(61, true)]
    public void AnInstant_IsLateOnlyWhenTheTimeIsMoreThanTheThresholdAfterIt(int secondsAfter, bool late)
    {
        var due = DueInstants.Scan(Hourly, TimeZoneInfo.Utc, Two, Two.AddSeconds(secondsAfter), Minute, mostRecent: 1);

        (due.Count, due.Late, due.OnTime.Count).Should().Be((1L, late ? 1L : 0L, late ? 0 : 1));
        (due.First, due.Newest, due.NewestLate).Should().Be((Two, Two, late ? Two : (DateTimeOffset?)null));
        due.NextAfterNow.Should().Be(At(2026, 11, 10, 3));
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "REQ-217")]
    public void AfterAnOutage_EveryInstantFromTheNextRunToNowIsDue_TheOlderLate_AndTheMostRecentAreKept()
    {
        var due = DueInstants.Scan(Hourly, TimeZoneInfo.Utc, Two, At(2026, 11, 10, 5, 0, 30), Minute, mostRecent: 2);

        (due.Count, due.Late, due.First, due.Newest, due.NewestLate).Should().Be(
            (4L, 3L, (DateTimeOffset?)Two, (DateTimeOffset?)At(2026, 11, 10, 5), (DateTimeOffset?)At(2026, 11, 10, 4)));
        due.OnTime.Should().Equal(At(2026, 11, 10, 5));
        due.MostRecent.Should().Equal(At(2026, 11, 10, 4), At(2026, 11, 10, 5));
        due.BeforeMostRecent.Should().Be(At(2026, 11, 10, 3));
        due.NextAfterNow.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    public void OnAScheduleMoreFrequentThanTheThreshold_EveryDueInstantButTheNewestIsLate()
    {
        var due = DueInstants.Scan(Schedule.Parse("@every 00:00:10"), TimeZoneInfo.Utc, Two, Two.AddSeconds(35), Minute, mostRecent: 1);

        (due.Count, due.Late, due.NewestLate).Should().Be((4L, 3L, (DateTimeOffset?)Two.AddSeconds(20)));
        due.OnTime.Should().Equal(Two.AddSeconds(30));
        due.TriggerLandsBefore(Minute).Should().Be(Two.AddSeconds(40), "the next instant falls due before 02:00:30 turns late");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public void BeforeTheNextRun_NothingIsDue_AndTheNextRunIsTheNextInstant()
    {
        var due = DueInstants.Scan(Hourly, TimeZoneInfo.Utc, Two, Two.AddTicks(-1), Minute, mostRecent: 1);

        (due.Count, due.First, due.Newest, due.OnTime.Count, due.MostRecent.Count).Should().Be((0L, (DateTimeOffset?)null, (DateTimeOffset?)null, 0, 0));
        due.NextAfterNow.Should().Be(Two);
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [InlineData(10, (60 * TimeSpan.TicksPerSecond) + 1)]
    [InlineData(70, 3600 * TimeSpan.TicksPerSecond)]
    public void ATriggersJudgement_HoldsUntilAnOnTimeInstantTurnsLate_OrTheNextFallsDue(int secondsAfter, long holdsForTicks)
    {
        var due = DueInstants.Scan(Hourly, TimeZoneInfo.Utc, Two, Two.AddSeconds(secondsAfter), Minute, mostRecent: 1);

        due.TriggerLandsBefore(Minute).Should().Be(Two.AddTicks(holdsForTicks), "02:00 turns late a tick after 02:01, and 03:00 falls due at 03:00");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    public void AScheduleWithNoFurtherInstant_LeavesTheJudgementOfLateInstantsHoldingForever()
    {
        var once = new OnceSchedule(Two);

        var due = DueInstants.Scan(once, TimeZoneInfo.Utc, Two, Two.AddHours(1), Minute, mostRecent: 1);

        (due.Count, due.Late, due.NextAfterNow).Should().Be((1L, 1L, (DateTimeOffset?)null));
        due.TriggerLandsBefore(Minute).Should().BeNull();
    }

    private sealed class OnceSchedule(DateTimeOffset at) : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) => after < at ? at : null;

        public override string ToString() => $"once at {at:O}";
    }
}
