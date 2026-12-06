using System.Globalization;
using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class ClockOffsetTests
{
    private static readonly DateTimeOffset _before = SampleResults.StartedAt;

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(10, 5, 0)]
    [InlineData(10, 8, 3)]
    [InlineData(10, -2, -7)]
    [InlineData(0, 4, 4)]
    [InlineData(30, 15, 0)]
    public void ClockSample_OffsetIsTheStoresClockMinusTheRoundTripsMidpoint(double roundTripMs, double storeAfterBeforeMs, double expectedOffsetMs)
    {
        var sample = Sample(_before, roundTripMs, storeAfterBeforeMs);

        sample.RoundTrip.Should().Be(TimeSpan.FromMilliseconds(roundTripMs));
        sample.Offset.Should().Be(TimeSpan.FromMilliseconds(expectedOffsetMs));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FromSamples_TakesTheSampleWithTheShortestRoundTrip()
    {
        var samples = new[]
        {
            Sample(_before, roundTripMs: 12, storeAfterBeforeMs: 20),
            Sample(_before.AddSeconds(1), roundTripMs: 2, storeAfterBeforeMs: 3),
            Sample(_before.AddSeconds(2), roundTripMs: 6, storeAfterBeforeMs: -10),
        };

        var offset = ClockOffset.FromSamples(samples);

        offset.Should().Be(new ClockOffset(TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(2)));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FromSamples_OneSample_IsThatSamplesOffset()
    {
        var sample = Sample(_before, roundTripMs: 40, storeAfterBeforeMs: 50);

        ClockOffset.FromSamples([sample]).Should().Be(new ClockOffset(sample.Offset, sample.RoundTrip));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FromSamples_NoSamples_IsRejected()
    {
        var none = () => ClockOffset.FromSamples([]);
        var nullSamples = () => ClockOffset.FromSamples(null!);

        none.Should().ThrowExactly<ArgumentException>().WithParameterName("samples");
        nullSamples.Should().ThrowExactly<ArgumentNullException>().WithParameterName("samples");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(0)]
    [InlineData(4.999)]
    [InlineData(5)]
    [InlineData(-5)]
    [InlineData(-0.5)]
    public void Disagreement_WithinTheToleranceEitherWay_IsNull(double offsetMs)
    {
        var offset = new ClockOffset(TimeSpan.FromMilliseconds(offsetMs), TimeSpan.FromMilliseconds(1));

        offset.Disagreement.Should().BeNull();
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(5.001, "5.001 ms ahead of this machine's")]
    [InlineData(250, "250 ms ahead of this machine's")]
    [InlineData(-5.001, "5.001 ms behind this machine's")]
    [InlineData(-12.5, "12.5 ms behind this machine's")]
    public void Disagreement_BeyondTheTolerance_SaysHowFarAheadOrBehind(double offsetMs, string expected)
    {
        var offset = new ClockOffset(TimeSpan.FromMilliseconds(offsetMs), TimeSpan.FromMilliseconds(1));

        offset.Disagreement.Should().StartWith("the store's clock is " + expected).And.Contain("5 ms tolerated");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Disagreement_OneTickBeyondTheTolerance_IsNotNull()
    {
        var ahead = new ClockOffset(ClockOffset.Tolerance + TimeSpan.FromTicks(1), TimeSpan.Zero);
        var behind = new ClockOffset(-ClockOffset.Tolerance - TimeSpan.FromTicks(1), TimeSpan.Zero);

        ahead.Disagreement.Should().Contain("ahead of");
        behind.Disagreement.Should().Contain("behind");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Disagreement_UnderACommaDecimalCulture_UsesAPoint()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        string? text;
        try
        {
            text = new ClockOffset(TimeSpan.FromMilliseconds(12.5), TimeSpan.Zero).Disagreement;
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        text.Should().Contain("12.5 ms ahead of");
    }

    private static ClockSample Sample(DateTimeOffset before, double roundTripMs, double storeAfterBeforeMs) =>
        new(before, before.AddMilliseconds(storeAfterBeforeMs), before.AddMilliseconds(roundTripMs));
}
