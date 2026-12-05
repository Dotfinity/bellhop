using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class ScheduleLeadsTests
{
    [Fact]
    [Trait("Req", "TECH-123")]
    public void MinimumMeasured_IsTheSmallestLeadAfterTheWarmUp()
    {
        var leads = Milliseconds(-40, 1, 30, 7, 12);

        ScheduleLeads.MinimumMeasured(leads, warmUp: 2).Should().Be(TimeSpan.FromMilliseconds(7));
        ScheduleLeads.MinimumMeasured(leads, warmUp: 0).Should().Be(TimeSpan.FromMilliseconds(-40));
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(3, 4)]
    public void MinimumMeasured_NoMeasuredJobs_IsNull(int count, int warmUp)
    {
        var leads = Enumerable.Repeat(TimeSpan.FromMilliseconds(5), count).ToList();

        ScheduleLeads.MinimumMeasured(leads, warmUp).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void LateScheduling_EveryMeasuredLeadPositive_IsNull()
    {
        ScheduleLeads.LateScheduling(Milliseconds(5, 0.001, 30), warmUp: 0).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void LateScheduling_LateWarmUpJobs_IsNull()
    {
        ScheduleLeads.LateScheduling(Milliseconds(-50, 0, 5, 9), warmUp: 2).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(0)]
    [InlineData(-0.001)]
    [InlineData(-200)]
    public void LateScheduling_OneMeasuredLeadAtOrBelowZero_GivesTheReason(double lateMs)
    {
        var reason = ScheduleLeads.LateScheduling(Milliseconds(-50, 5, lateMs, 9), warmUp: 1);

        reason.Should().Be(
            "the harness scheduled 1 measured jobs at or after their due instant, so their lags measure the harness rather than Bellhop");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void LateScheduling_SeveralLateMeasuredJobs_CountsOnlyTheMeasuredOnes()
    {
        var reason = ScheduleLeads.LateScheduling(Milliseconds(-1, -1, -1, 0, 4, -3), warmUp: 2);

        reason.Should().StartWith("the harness scheduled 3 measured jobs ");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void LateScheduling_NoLeads_IsNull()
    {
        ScheduleLeads.LateScheduling([], warmUp: 0).Should().BeNull();
        ScheduleLeads.LateScheduling([], warmUp: 5).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void BadArguments_AreRejected()
    {
        var lateNull = () => ScheduleLeads.LateScheduling(null!, 0);
        var minimumNull = () => ScheduleLeads.MinimumMeasured(null!, 0);
        var lateNegative = () => ScheduleLeads.LateScheduling([], -1);
        var minimumNegative = () => ScheduleLeads.MinimumMeasured([], -1);

        lateNull.Should().ThrowExactly<ArgumentNullException>().WithParameterName("leads");
        minimumNull.Should().ThrowExactly<ArgumentNullException>().WithParameterName("leads");
        lateNegative.Should().ThrowExactly<ArgumentOutOfRangeException>().WithParameterName("warmUp");
        minimumNegative.Should().ThrowExactly<ArgumentOutOfRangeException>().WithParameterName("warmUp");
    }

    private static List<TimeSpan> Milliseconds(params double[] values) => [.. values.Select(TimeSpan.FromMilliseconds)];
}
