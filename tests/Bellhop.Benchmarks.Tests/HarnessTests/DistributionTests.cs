using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class DistributionTests
{
    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-5")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "NFR-9")]
    public void Of_OddCount_MedianIsTheMiddleValue()
    {
        var distribution = Distribution.Of([5.0, 1.0, 3.0]);

        distribution.Should().Be(new Distribution(Count: 3, P50: 3, P90: 5, P99: 5, Max: 5, Mean: 3));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-5")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "NFR-9")]
    public void Of_EvenCount_MedianIsTheMeanOfTheTwoMiddleValues()
    {
        var distribution = Distribution.Of([4.0, 1.0, 3.0, 2.0]);

        distribution.P50.Should().Be(2.5);
        distribution.Count.Should().Be(4);
        distribution.Max.Should().Be(4);
        distribution.Mean.Should().Be(2.5);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_UnsortedInput_GivesTheSameDistributionAsSortedInput()
    {
        double[] sorted = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 8.0, 13.0, 40.0];
        double[] shuffled = [13.0, 0.75, 40.0, 1.5, 0.5, 8.0, 2.0, 1.0, 3.0, 1.25];

        Distribution.Of(shuffled).Should().Be(Distribution.Of(sorted));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_SingleValue_EveryStatisticIsThatValue()
    {
        var distribution = Distribution.Of([1.7]);

        distribution.Should().Be(new Distribution(Count: 1, P50: 1.7, P90: 1.7, P99: 1.7, Max: 1.7, Mean: 1.7));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Of_NoValues_IsRejected()
    {
        var act = () => Distribution.Of([]);

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("values");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(9, 9, 9)]
    [InlineData(10, 9, 10)]
    [InlineData(11, 10, 11)]
    [InlineData(20, 18, 20)]
    [InlineData(100, 90, 99)]
    [InlineData(101, 91, 100)]
    [InlineData(200, 180, 198)]
    public void Of_ValuesOneToN_P90AndP99AreTheNearestRanks(int count, double expectedP90, double expectedP99)
    {
        var distribution = Distribution.Of(Enumerable.Range(1, count).Select(i => (double)i));

        distribution.P90.Should().Be(expectedP90);
        distribution.P99.Should().Be(expectedP99);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1, 1, 1)]
    [InlineData(1, 100, 1)]
    [InlineData(4, 50, 2)]
    [InlineData(5, 50, 3)]
    [InlineData(100, 1, 1)]
    [InlineData(101, 1, 2)]
    [InlineData(100, 100, 100)]
    public void NearestRank_IsTheValueAtTheCeilingOfPercentTimesCount(int count, int percent, double expected)
    {
        var sorted = Enumerable.Range(1, count).Select(i => (double)i).ToArray();

        Distribution.NearestRank(sorted, percent).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(-1)]
    public void NearestRank_PercentOutsideOneToHundred_IsRejected(int percent)
    {
        var act = () => Distribution.NearestRank([1.0, 2.0], percent);

        act.Should().ThrowExactly<ArgumentOutOfRangeException>().WithParameterName(nameof(percent));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void NearestRank_NoValues_IsRejected()
    {
        var act = () => Distribution.NearestRank([], 50);

        act.Should().ThrowExactly<ArgumentException>().WithParameterName("sorted");
    }
}
