using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class VerdictsTests
{
    private static readonly JobTally _allRan = new(Enqueued: 100, Executed: 100, Duplicates: 0);

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1.999, Verdict.Pass)]
    [InlineData(2.0, Verdict.Fail)]
    [InlineData(2.001, Verdict.Fail)]
    public void Judge_EnqueueMedianAgainst2Ms_PassesOnlyStrictlyBelow(double medianMs, Verdict expected)
    {
        Verdicts.Judge(_allRan, medianMs, Bound.Below(2, "ms")).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(99.999, Verdict.Pass)]
    [InlineData(100.0, Verdict.Fail)]
    [InlineData(250.0, Verdict.Fail)]
    public void Judge_ScheduleLagWithNotificationsAgainst100Ms_PassesOnlyStrictlyBelow(double medianMs, Verdict expected)
    {
        Verdicts.Judge(_allRan, medianMs, Bound.Below(100, "ms")).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(null, 999.0, Verdict.Pass)]
    [InlineData(null, 1_000.0, Verdict.Fail)]
    [InlineData(250.0, 249.9, Verdict.Pass)]
    [InlineData(250.0, 250.0, Verdict.Fail)]
    public void Judge_ScheduleLagWithoutNotificationsAgainstPollInterval_PassesOnlyStrictlyBelow(
        double? configuredPollIntervalMs, double medianMs, Verdict expected)
    {
        var options = new BellhopOptions();
        if (configuredPollIntervalMs is { } configured)
        {
            options.PollInterval = TimeSpan.FromMilliseconds(configured);
        }

        var bound = Bound.Below(options.PollInterval.TotalMilliseconds, "ms");

        Verdicts.Judge(_allRan, medianMs, bound).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(999.999, Verdict.Fail)]
    [InlineData(1_000.0, Verdict.Pass)]
    [InlineData(4_200.0, Verdict.Pass)]
    public void Judge_ThroughputAgainst1000PerSecond_PassesAtTheBoundAndAbove(double jobsPerSecond, Verdict expected)
    {
        Verdicts.Judge(_allRan, jobsPerSecond, Bound.NotBelow(1_000, "jobs/s")).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(98.999, Verdict.Fail)]
    [InlineData(99.0, Verdict.Pass)]
    [InlineData(100.0, Verdict.Pass)]
    public void Judge_CronOnTimePercentAgainst99_PassesAtTheBoundAndAbove(double onTimePercent, Verdict expected)
    {
        Verdicts.Judge(_allRan, onTimePercent, Bound.NotBelow(99, "%")).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(19.999, Verdict.Pass)]
    [InlineData(20.0, Verdict.Fail)]
    public void Judge_RedisEnqueueToStartMedianAgainst20Ms_PassesOnlyStrictlyBelow(double medianMs, Verdict expected)
    {
        Verdicts.Judge(_allRan, medianMs, Bound.Below(20, "ms")).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(99, false, 1.0)]
    [InlineData(99, false, 5.0)]
    [InlineData(0, false, 1.0)]
    [InlineData(99, true, 5_000.0)]
    [InlineData(99, true, 10.0)]
    public void Judge_FewerExecutedThanEnqueued_IsIncompleteWhateverTheValue(int executed, bool atLeast, double value)
    {
        var bound = atLeast ? Bound.NotBelow(1_000, "jobs/s") : Bound.Below(2, "ms");

        var verdict = Verdicts.Judge(new JobTally(Enqueued: 100, executed, Duplicates: 0), value, bound);

        verdict.Should().Be(Verdict.Incomplete);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Judge_FewerExecutedThanEnqueuedThoughDuplicatesMakeUpTheCount_IsIncomplete()
    {
        var verdict = Verdicts.Judge(new JobTally(Enqueued: 100, Executed: 99, Duplicates: 1), 1.0, Bound.Below(2, "ms"));

        verdict.Should().Be(Verdict.Incomplete, "a repeat execution of one job does not stand in for another job that never ran");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Judge_NoValue_IsIncompleteEvenWhenEveryJobRan()
    {
        Verdicts.Judge(_allRan, value: null, Bound.Below(2, "ms")).Should().Be(Verdict.Incomplete);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1.0, Verdict.Pass)]
    [InlineData(3.0, Verdict.Fail)]
    public void Judge_DuplicateExecutions_DoNotChangeTheVerdict(double value, Verdict expected)
    {
        var verdict = Verdicts.Judge(new JobTally(Enqueued: 100, Executed: 100, Duplicates: 7), value, Bound.Below(2, "ms"));

        verdict.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Judge_NullArguments_AreRejected()
    {
        var noJobs = () => Verdicts.Judge(null!, 1.0, Bound.Below(2, "ms"));
        var noBound = () => Verdicts.Judge(_allRan, 1.0, null!);

        noJobs.Should().ThrowExactly<ArgumentNullException>().WithParameterName("jobs");
        noBound.Should().ThrowExactly<ArgumentNullException>().WithParameterName("bound");
    }
}
