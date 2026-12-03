using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class MeasureSizesTests
{
    public static TheoryData<BenchmarkMode> MeasuringModes => [.. Enum.GetValues<BenchmarkMode>().Where(mode => mode != BenchmarkMode.Off)];

    [Theory]
    [Trait("Req", "TECH-123")]
    [MemberData(nameof(MeasuringModes))]
    public void For_MeasuringMode_HasSizes(BenchmarkMode mode)
    {
        var act = () => MeasureSizes.For(mode);

        act.Should().NotThrow();
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-6")]
    [MemberData(nameof(MeasuringModes))]
    public void For_MeasuringMode_SpacesDueInstantsByNoDivisorOfASecond(BenchmarkMode mode)
    {
        var spacing = MeasureSizes.For(mode).ScheduleSpacing;

        (TimeSpan.TicksPerSecond % spacing.Ticks).Should().NotBe(0, "instants must fall at every phase of the one-second poll");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-6")]
    [MemberData(nameof(MeasuringModes))]
    public void For_MeasuringMode_LeavesScheduledJobsAfterTheWarmUp(BenchmarkMode mode)
    {
        var sizes = MeasureSizes.For(mode);

        sizes.ScheduleWarmUp.Should().BeLessThan(sizes.ScheduleJobs, "the schedule's job count includes its warm-up");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(BenchmarkMode.Off)]
    [InlineData((BenchmarkMode)42)]
    public void For_ModeThatMeasuresNothing_IsRejected(BenchmarkMode mode)
    {
        var act = () => MeasureSizes.For(mode);

        act.Should().ThrowExactly<ArgumentOutOfRangeException>().WithParameterName(nameof(mode));
    }
}
