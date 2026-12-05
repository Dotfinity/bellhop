using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class SteadyRateTests
{
    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_TenEnds_DropsTheFirstAndLastTenthAndRatesBetweenTheMarks()
    {
        // A slow start and a long tail, which the steady part must not see.
        var ends = Milliseconds(0, 1_000, 1_100, 1_200, 1_300, 1_400, 1_500, 1_600, 1_700, 60_000);

        var rate = SteadyRate.Of(ends);

        rate.Count.Should().Be(7);
        rate.Window.Should().Be(TimeSpan.FromMilliseconds(700));
        rate.JobsPerSecond.Should().BeApproximately(10, 1e-9);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_HundredEnds_UsesTheEndsFromTheTenthToTheNinetiethPercent()
    {
        var ends = Enumerable.Range(0, 100).Select(i => TimeSpan.FromMilliseconds(i * 10)).ToList();

        var rate = SteadyRate.Of(ends);

        rate.Count.Should().Be(79);
        rate.Window.Should().Be(TimeSpan.FromMilliseconds(790), "the marks are the 11th end, at 100 ms, and the 90th, at 890 ms");
        rate.JobsPerSecond.Should().BeApproximately(100, 1e-9);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_EndsInAnyOrder_GivesTheSameRateAsInOrder()
    {
        var ordered = Milliseconds(0, 1_000, 1_100, 1_200, 1_300, 1_400, 1_500, 1_600, 1_700, 60_000);
        var shuffled = Milliseconds(1_500, 60_000, 1_100, 0, 1_700, 1_300, 1_000, 1_600, 1_200, 1_400);

        SteadyRate.Of(shuffled).Should().Be(SteadyRate.Of(ordered));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_TwoEnds_KeepsBothAndRatesTheOneInterval()
    {
        var rate = SteadyRate.Of(Milliseconds(100, 600));

        rate.Should().Be(new SteadyRate(2, 1, TimeSpan.FromMilliseconds(500)));
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(0)]
    [InlineData(1)]
    public void Of_FewerThanTwoEnds_IsRejected(int count)
    {
        var ends = Enumerable.Range(0, count).Select(i => TimeSpan.FromSeconds(i)).ToList();

        var act = () => SteadyRate.Of(ends);

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("ends");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_EveryEndAtOneInstant_IsRejectedAsSpanningNoTime()
    {
        var act = () => SteadyRate.Of(Milliseconds(500, 500, 500));

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("ends");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_OnlyTheSteadyPartAtOneInstant_IsRejectedThoughTheTailsSpanTime()
    {
        var act = () => SteadyRate.Of(Milliseconds(0, 500, 500, 500, 500, 500, 500, 500, 500, 9_000));

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("ends");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(10_000, Verdict.Pass)]
    [InlineData(10_010, Verdict.Fail)]
    public void Of_ThousandCompletionsOverTheSteadySecond_PassesTheThroughputBoundExactly(long ticksBetweenEnds, Verdict expected)
    {
        // 1,251 ends: the marks are the 126th and the 1,126th, 1,000 intervals apart.
        var ends = Enumerable.Range(0, 1_251).Select(i => TimeSpan.FromTicks(i * ticksBetweenEnds)).ToList();
        var rate = SteadyRate.Of(ends);

        var verdict = Verdicts.Judge(new JobTally(1_251, 1_251, 0), rate.JobsPerSecond, Bound.NotBelow(1_000, "jobs/s"));

        rate.Count.Should().Be(1_000);
        verdict.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void TryOf_EndsThatGiveARate_GivesTheSameRateAsOfAndNoReason()
    {
        var ends = Milliseconds(0, 1_000, 1_100, 1_200, 1_300, 1_400, 1_500, 1_600, 1_700, 60_000);

        var rate = SteadyRate.TryOf(ends, out var whyNone);

        rate.Should().Be(SteadyRate.Of(ends));
        whyNone.Should().BeNull();
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(0)]
    [InlineData(1)]
    public void TryOf_FewerThanTwoEnds_IsNullSayingHowManyThereAre(int count)
    {
        var ends = Enumerable.Range(0, count).Select(i => TimeSpan.FromSeconds(i)).ToList();

        var rate = SteadyRate.TryOf(ends, out var whyNone);

        rate.Should().BeNull();
        whyNone.Should().Be($"a steady rate needs at least two job ends, and there are {count}");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(new double[] { 500, 500 })]
    [InlineData(new double[] { 500, 500, 500 })]
    [InlineData(new double[] { 0, 500, 500, 500, 500, 500, 500, 500, 500, 9_000 })]
    public void TryOf_SteadyPartSpansNoTime_IsNullSayingSoRatherThanThrowing(double[] endsMs)
    {
        var rate = SteadyRate.TryOf(Milliseconds(endsMs), out var whyNone);

        rate.Should().BeNull();
        whyNone.Should().Be("the steady part of the run spans no time, so it has no rate");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_NoSteadySpan_ThrowsWithTryOfsReason()
    {
        var ends = Milliseconds(500, 500);
        SteadyRate.TryOf(ends, out var whyNone);

        var act = () => SteadyRate.Of(ends);

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("ends").WithMessage(whyNone + "*");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void TryOf_NoEnds_IsRejected()
    {
        var act = () => SteadyRate.TryOf(null!, out _);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("ends");
    }

    private static List<TimeSpan> Milliseconds(params double[] values) => [.. values.Select(TimeSpan.FromMilliseconds)];
}
