using Bellhop.Nodes;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// How long a duty waits for the next due instant its store reported: the whole interval when nothing is due within it,
/// none when it is due already, and otherwise the time until it, rounded up to whole milliseconds with one more, so a
/// timer that counts whole milliseconds never wakes before the instant, but never longer than the interval.
/// </summary>
public sealed class DueWaitTests
{
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    public static TheoryData<TimeSpan, TimeSpan> RoundedUp => new()
    {
        { TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(2) },
        { TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - 1), TimeSpan.FromMilliseconds(2) },
        { TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2) },
        { TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(6) },
        { TimeSpan.FromMilliseconds(5) + TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(7) },
        { TimeSpan.FromMilliseconds(5.2), TimeSpan.FromMilliseconds(7) },
        { TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(301) },
        { TimeSpan.FromMilliseconds(998), TimeSpan.FromMilliseconds(999) },
    };

    public static TheoryData<TimeSpan> NotYetDueWithinTheLastMillisecond => new(
        TimeSpan.FromMilliseconds(999),
        TimeSpan.FromMilliseconds(999.5),
        _second - TimeSpan.FromTicks(1));

    public static TheoryData<TimeSpan> AtOrBeyondTheInterval => new(
        _second,
        _second + TimeSpan.FromTicks(1),
        TimeSpan.FromHours(1),
        TimeSpan.MaxValue - TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond),
        TimeSpan.MaxValue);

    public static TheoryData<TimeSpan> DueAlready => new(TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromSeconds(-5), TimeSpan.MinValue);

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    public void NothingDueWithinTheInterval_WaitsTheWholeInterval()
    {
        DueWait.For(null, _second).Should().Be(_second, "an idle duty passes once per interval, as before");
    }

    [Theory]
    [Trait("Req", "REQ-122")]
    [MemberData(nameof(DueAlready))]
    public void SomethingDueAlready_WaitsNoTime(TimeSpan untilDue)
    {
        DueWait.For(untilDue, _second).Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-6")]
    [MemberData(nameof(RoundedUp))]
    public void SomethingDueWithinTheInterval_WaitsUntilIt_RoundedUpToWholeMilliseconds_AndOneMore(TimeSpan untilDue, TimeSpan expected)
    {
        var wait = DueWait.For(untilDue, _second);

        wait.Should().Be(expected);
        wait.Ticks.Should().BeGreaterThan(untilDue.Ticks + TimeSpan.TicksPerMillisecond - 1, "a timer that drops part of a millisecond still wakes after the instant");
    }

    [Theory]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    [MemberData(nameof(NotYetDueWithinTheLastMillisecond))]
    public void SomethingDueInTheIntervalsLastMillisecond_WaitsNoLongerThanTheInterval(TimeSpan untilDue)
    {
        DueWait.For(untilDue, _second).Should().Be(_second);
    }

    [Theory]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "NFR-10")]
    [MemberData(nameof(AtOrBeyondTheInterval))]
    public void SomethingDueAtOrBeyondTheInterval_WaitsTheInterval_WithoutOverflowing(TimeSpan untilDue)
    {
        DueWait.For(untilDue, _second).Should().Be(_second);
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public void AtTheLongestPollInterval_SomethingDueJustBeforeItsEnd_WaitsTheInterval()
    {
        var day = TimeSpan.FromDays(1);

        DueWait.For(day - TimeSpan.FromTicks(1), day).Should().Be(day);
        DueWait.For(day - TimeSpan.FromMilliseconds(2), day).Should().Be(day - TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    public void AnIntervalShorterThanAMillisecond_CapsTheRoundedWait()
    {
        var interval = TimeSpan.FromTicks(5_000);

        DueWait.For(TimeSpan.FromTicks(10), interval).Should().Be(interval, "two whole milliseconds would be longer than the interval");
        DueWait.For(null, interval).Should().Be(interval);
    }
}
