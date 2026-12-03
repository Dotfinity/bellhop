using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class MeasureResultTests
{
    [Theory]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-5")]
    [InlineData(10, 1.999, Verdict.Pass)]
    [InlineData(10, 2.0, Verdict.Fail)]
    [InlineData(9, 1.0, Verdict.Incomplete)]
    [InlineData(9, 2.5, Verdict.Incomplete)]
    public void Verdict_JudgesTheResultsOwnJobsValueAndBound(int executed, double value, Verdict expected)
    {
        var result = SampleResults.Result(value: value, bound: Bound.Below(2, "ms"), jobs: new JobTally(10, executed, 0));

        result.Verdict.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Verdict_NothingMeasured_IsIncomplete()
    {
        var result = SampleResults.Result(value: null);

        result.Verdict.Should().Be(Verdict.Incomplete);
    }
}
