using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// How a trigger judges a job's due instants at a store time: which are due, which late, which it keeps, and the time
/// from which that judgement no longer holds.
/// </summary>
public sealed class DueInstantsTests
{
    private static readonly ISchedule _hourly = Schedule.Parse("0 * * * *");
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset _two = At(2026, 11, 10, 2);
    private static readonly ISchedule _everySecond = Schedule.Parse("* * * * * *");
    private static readonly TimeSpan _fiveSeconds = TimeSpan.FromSeconds(5);

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [InlineData(0, false)]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(61, true)]
    public void AnInstant_IsLateOnlyWhenTheTimeIsMoreThanTheThresholdAfterIt(int secondsAfter, bool late)
    {
        var due = DueInstants.Scan(_hourly, TimeZoneInfo.Utc, _two, _two.AddSeconds(secondsAfter), _minute, mostRecent: 1);

        (due.Count, due.Late, due.OnTime.Count).Should().Be((1L, late ? 1L : 0L, late ? 0 : 1));
        (due.First, due.Newest, due.NewestLate).Should().Be((_two, _two, late ? _two : (DateTimeOffset?)null));
        due.NextAfterNow.Should().Be(At(2026, 11, 10, 3));
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "REQ-217")]
    public void AfterAnOutage_EveryInstantFromTheNextRunToNowIsDue_TheOlderLate_AndTheMostRecentAreKept()
    {
        var due = DueInstants.Scan(_hourly, TimeZoneInfo.Utc, _two, At(2026, 11, 10, 5, 0, 30), _minute, mostRecent: 2);

        (due.Count, due.Late, due.First, due.Newest, due.NewestLate).Should().Be(
            (4L, 3L, (DateTimeOffset?)_two, (DateTimeOffset?)At(2026, 11, 10, 5), (DateTimeOffset?)At(2026, 11, 10, 4)));
        due.OnTime.Should().Equal(At(2026, 11, 10, 5));
        due.MostRecent.Should().Equal(At(2026, 11, 10, 4), At(2026, 11, 10, 5));
        due.BeforeMostRecent.Should().Be(At(2026, 11, 10, 3));
        due.NextAfterNow.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    public void OnAScheduleMoreFrequentThanTheThreshold_EveryDueInstantWithinTheThresholdIsOnTime()
    {
        var due = DueInstants.Scan(Schedule.Parse("@every 00:00:10"), TimeZoneInfo.Utc, _two, _two.AddSeconds(35), _minute, mostRecent: 1);

        (due.Count, due.Late, due.NewestLate, due.Partial).Should().Be((4L, 0L, (DateTimeOffset?)null, false));
        due.OnTime.Should().Equal(_two, _two.AddSeconds(10), _two.AddSeconds(20), _two.AddSeconds(30));
        due.NextAfterNow.Should().Be(_two.AddSeconds(40));
        due.TriggerLandsBefore(_minute).Should().Be(_two.AddSeconds(40), "the next instant falls due before 02:00 turns late");
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    public void OnAOneSecondSchedule_TheInstantsMoreThanTheThresholdLateComeFirst_AndEveryLaterOneIsOnTime()
    {
        var due = DueInstants.Scan(_everySecond, TimeZoneInfo.Utc, _two, _two.AddSeconds(7.5), _fiveSeconds, mostRecent: 1);

        (due.Count, due.Late, due.First, due.NewestLate, due.Newest).Should().Be(
            (8L, 3L, (DateTimeOffset?)_two, (DateTimeOffset?)_two.AddSeconds(2), (DateTimeOffset?)_two.AddSeconds(7)), "02:00:02 is 5.5 s late, 02:00:03 4.5 s");
        due.OnTime.Should().Equal(Seconds(3, 7));
        (due.NextAfterNow, due.Partial).Should().Be((_two.AddSeconds(8), false));
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "INV-207")]
    public void ATriggersJudgement_OfSeveralOnTimeInstants_HoldsUntilTheOldestTurnsLate()
    {
        var due = DueInstants.Scan(Schedule.Parse("@every 00:00:40"), TimeZoneInfo.Utc, _two, _two.AddSeconds(50), _minute, mostRecent: 1);

        due.OnTime.Should().Equal(_two, _two.AddSeconds(40));
        due.TriggerLandsBefore(_minute).Should().Be(
            _two.AddMinutes(1).AddTicks(1), "02:00 turns late a tick after 02:01, before the next instant falls due at 02:01:20");
    }

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "INV-212")]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    public void AScan_StopsBeforeTheFirstOnTimeInstantBeyondItsLimit_AndLeavesItAsTheNextRun(int maxOnTime, bool partial)
    {
        // 02:00:00 to 02:00:05 are late and 02:00:06 to 02:00:10 on time at 02:00:10.5.
        var now = _two.AddSeconds(10.5);

        var due = DueInstants.Scan(_everySecond, TimeZoneInfo.Utc, _two, now, _fiveSeconds, mostRecent: 2, maxOnTime);

        var covered = Math.Min(maxOnTime, 5);
        (due.Partial, due.Late, due.NewestLate).Should().Be((partial, 6L, (DateTimeOffset?)_two.AddSeconds(5)), "every late instant is covered");
        due.OnTime.Should().Equal(Seconds(6, 5 + covered));
        (due.Count, due.Newest).Should().Be((6L + covered, (DateTimeOffset?)_two.AddSeconds(5 + covered)));
        due.MostRecent.Should().Equal(Seconds(4 + covered, 5 + covered));
        due.NextAfterNow.Should().Be(_two.AddSeconds(6 + covered), partial ? "the first instant left is due already" : "the schedule's next instant");
        due.TriggerLandsBefore(_fiveSeconds).Should().Be(
            partial ? _two.AddSeconds(11).AddTicks(1) : _two.AddSeconds(11),
            partial
                ? "a partial scan's judgement holds until 02:00:06 turns late, though the instant it left is due"
                : "02:00:11 falls due a tick before 02:00:06 turns late");
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    public void ScansFromWhereAPartialScanStopped_CoverEveryDueInstantOnce()
    {
        var now = _two.AddSeconds(10.5);
        var covered = new List<DateTimeOffset>();
        var late = 0L;

        DueInstants due;
        var start = _two;
        do
        {
            due = DueInstants.Scan(_everySecond, TimeZoneInfo.Utc, start, now, _fiveSeconds, mostRecent: 1, maxOnTime: 2);
            covered.AddRange(due.OnTime);
            late += due.Late;
            start = due.NextAfterNow!.Value;
        }
        while (due.Partial);

        (late, start).Should().Be((6L, _two.AddSeconds(11)), "the late instants are all in the first scan");
        covered.Should().Equal(Seconds(6, 10), "each on-time instant is covered by exactly one scan");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public void BeforeTheNextRun_NothingIsDue_AndTheNextRunIsTheNextInstant()
    {
        var due = DueInstants.Scan(_hourly, TimeZoneInfo.Utc, _two, _two.AddTicks(-1), _minute, mostRecent: 1);

        (due.Count, due.First, due.Newest, due.OnTime.Count, due.MostRecent.Count).Should().Be((0L, (DateTimeOffset?)null, (DateTimeOffset?)null, 0, 0));
        due.NextAfterNow.Should().Be(_two);
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [InlineData(10, (60 * TimeSpan.TicksPerSecond) + 1)]
    [InlineData(70, 3600 * TimeSpan.TicksPerSecond)]
    public void ATriggersJudgement_HoldsUntilAnOnTimeInstantTurnsLate_OrTheNextFallsDue(int secondsAfter, long holdsForTicks)
    {
        var due = DueInstants.Scan(_hourly, TimeZoneInfo.Utc, _two, _two.AddSeconds(secondsAfter), _minute, mostRecent: 1);

        due.TriggerLandsBefore(_minute).Should().Be(_two.AddTicks(holdsForTicks), "02:00 turns late a tick after 02:01, and 03:00 falls due at 03:00");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    public void AScheduleWithNoFurtherInstant_LeavesTheJudgementOfLateInstantsHoldingForever()
    {
        var once = new OnceSchedule(_two);

        var due = DueInstants.Scan(once, TimeZoneInfo.Utc, _two, _two.AddHours(1), _minute, mostRecent: 1);

        (due.Count, due.Late, due.NextAfterNow).Should().Be((1L, 1L, (DateTimeOffset?)null));
        due.TriggerLandsBefore(_minute).Should().BeNull();
    }

    /// <summary>The instants from 02:00 plus <paramref name="first"/> seconds to plus <paramref name="last"/>, one a second.</summary>
    private static DateTimeOffset[] Seconds(int first, int last) =>
        [.. Enumerable.Range(first, Math.Max(0, last - first + 1)).Select(s => _two.AddSeconds(s))];

    private sealed class OnceSchedule(DateTimeOffset at) : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) => after < at ? at : null;

        public override string ToString() => $"once at {at:O}";
    }
}
