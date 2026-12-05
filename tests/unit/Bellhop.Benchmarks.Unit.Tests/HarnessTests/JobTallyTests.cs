using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class JobTallyTests
{
    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(10, 10, 0, true)]
    [InlineData(10, 10, 4, true)]
    [InlineData(10, 9, 0, false)]
    [InlineData(10, 9, 1, false)]
    [InlineData(1, 0, 0, false)]
    [InlineData(0, 0, 0, true)]
    public void AllExecuted_HoldsOnlyWhenEveryEnqueuedJobRanAtLeastOnce(int enqueued, int executed, int duplicates, bool expected)
    {
        new JobTally(enqueued, executed, duplicates).AllExecuted.Should().Be(expected);
    }
}
