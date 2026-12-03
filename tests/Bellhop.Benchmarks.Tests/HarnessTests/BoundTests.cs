using System.Globalization;
using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class BoundTests
{
    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(2, 1.999, true)]
    [InlineData(2, 2, false)]
    [InlineData(2, 2.001, false)]
    [InlineData(2, 0, true)]
    [InlineData(100, 99.999, true)]
    [InlineData(100, 100, false)]
    public void Below_IsMetOnlyStrictlyBelowTheLimit(double limit, double value, bool expected)
    {
        Bound.Below(limit, "ms").IsMet(value).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1_000, 999.999, false)]
    [InlineData(1_000, 1_000, true)]
    [InlineData(1_000, 1_000.001, true)]
    [InlineData(99, 98.999, false)]
    [InlineData(99, 99, true)]
    [InlineData(99, 100, true)]
    public void NotBelow_IsMetAtTheLimitAndAbove(double limit, double value, bool expected)
    {
        Bound.NotBelow(limit, "jobs/s").IsMet(value).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(false, 2, "ms", "< 2 ms")]
    [InlineData(false, 0.25, "ms", "< 0.25 ms")]
    [InlineData(false, 1_000, "ms", "< 1000 ms")]
    [InlineData(true, 1_000, "jobs/s", "≥ 1000 jobs/s")]
    [InlineData(true, 99, "%", "≥ 99 %")]
    public void Text_StatesTheConditionWithTheLimitAndUnit(bool atLeast, double limit, string unit, string expected)
    {
        var bound = atLeast ? Bound.NotBelow(limit, unit) : Bound.Below(limit, unit);

        bound.Text.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Text_UnderACommaDecimalCulture_UsesAPoint()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Bound.Below(0.5, "ms").Text.Should().Be("< 0.5 ms");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
