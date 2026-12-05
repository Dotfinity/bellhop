using Bellhop.Execution;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Execution;

/// <summary>
/// The worker's slot usage, from which a node's samples work out its worker utilisation: the runs under way, and the
/// slot time all runs have held, summed over the slots, on the node's clock.
/// </summary>
public sealed class SlotUsageTests
{
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    [Fact]
    [Trait("Req", "REQ-314")]
    public void ANewUsage_HasNoRunAndNoHeldTime_HoweverLongTheClockRuns()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var usage = new SlotUsage(clock);

        clock.Advance(TimeSpan.FromHours(1));

        usage.Read().Should().Be((0, TimeSpan.Zero));
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public void ARun_HoldsItsSlotFromItsStartToItsEnd_AndNotAfter()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var usage = new SlotUsage(clock);
        clock.Advance(3 * _second);

        usage.Started();
        clock.Advance(10 * _second);
        var during = usage.Read();
        usage.Ended();
        clock.Advance(5 * _second);

        during.Should().Be((1, 10 * _second), "the time before the run started is not held");
        usage.Read().Should().Be((0, 10 * _second), "an ended run holds no more time");
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public void OverlappingRuns_EachAddTheirOwnTime_SummedOverTheSlots()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var usage = new SlotUsage(clock);
        var reads = new List<(int Running, TimeSpan Held)>();

        // One run from 0 s to 5 s, another from 2 s to 9 s: 5 + 7 = 12 slot-seconds.
        usage.Started();
        clock.Advance(2 * _second);
        usage.Started();
        reads.Add(usage.Read());
        clock.Advance(3 * _second);
        usage.Ended();
        reads.Add(usage.Read());
        clock.Advance(4 * _second);
        usage.Ended();
        reads.Add(usage.Read());

        reads.Should().Equal((2, 2 * _second), (1, 8 * _second), (0, 12 * _second));
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public void Reading_ChangesNothing_SoTwoReadsAtOneMomentAgree()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var usage = new SlotUsage(clock);
        usage.Started();
        clock.Advance(7 * _second);

        var first = usage.Read();
        var second = usage.Read();
        clock.Advance(_second);

        (first, second).Should().Be(((1, 7 * _second), (1, 7 * _second)));
        usage.Read().Should().Be((1, 8 * _second), "reading does not restart the run's time");
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task RunsStartedAndEndedOnManyThreadsAtOnce_LeaveNoRunCounted()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var usage = new SlotUsage(clock);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () =>
            {
                for (var i = 0; i < 10_000; i++)
                {
                    usage.Started();
                    usage.Ended();
                }
            },
            TestContext.Current.CancellationToken)));

        usage.Read().Should().Be((0, TimeSpan.Zero), "every start was matched by its end, and the clock never moved");
    }
}
