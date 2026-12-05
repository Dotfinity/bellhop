using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>What a store answers GetJobCountsAsync with, which every store, a custom one included, must build validly.</summary>
public sealed class JobCountsTests
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);

    [Fact]
    [Trait("Req", "REQ-307")]
    public void ValidCounts_AreKept_AtTheStoresTimeInUtc_AndCopied()
    {
        var byState = Every(3);
        var at = new DateTimeOffset(2026, 11, 10, 11, 0, 0, TimeSpan.FromHours(2));

        var counts = new JobCounts(at, _window, byState, succeeded: 4, failedAttempts: 5);
        byState[JobState.Enqueued] = 99;

        counts.At.Should().Be(at);
        counts.At.Offset.Should().Be(TimeSpan.Zero);
        (counts.Window, counts.Succeeded, counts.FailedAttempts).Should().Be((_window, 4L, 5L));
        counts.ByState.Should().BeEquivalentTo(Every(3), "the counts are a copy, which the store's dictionary no longer changes");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public void ZeroCounts_AreValid()
    {
        var counts = new JobCounts(DateTimeOffset.UnixEpoch, TimeSpan.FromTicks(1), Every(0), 0, 0);

        counts.ByState.Values.Should().AllSatisfy(c => c.Should().Be(0));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public void NoCountsByState_AreRefused()
    {
        var create = () => new JobCounts(DateTimeOffset.UnixEpoch, _window, null!, 0, 0);

        create.Should().Throw<ArgumentNullException>().WithParameterName("byState");
    }

    public static TheoryData<JobState> States => new(Enum.GetValues<JobState>());

    [Theory]
    [MemberData(nameof(States))]
    [Trait("Req", "REQ-307")]
    public void CountsByState_MissingAState_AreRefused(JobState missing)
    {
        var byState = Every(1);
        byState.Remove(missing);

        var create = () => new JobCounts(DateTimeOffset.UnixEpoch, _window, byState, 0, 0);

        create.Should().Throw<ArgumentException>().WithParameterName("byState").WithMessage($"*{missing}*");
    }

    [Theory]
    [MemberData(nameof(States))]
    [Trait("Req", "REQ-307")]
    public void ANegativeCountOfAState_IsRefused(JobState negative)
    {
        var byState = Every(1);
        byState[negative] = -1;

        var create = () => new JobCounts(DateTimeOffset.UnixEpoch, _window, byState, 0, 0);

        create.Should().Throw<ArgumentException>().WithParameterName("byState");
    }

    [Theory]
    [InlineData(0L, 0L, 0L, "window")]
    [InlineData(-1L, 0L, 0L, "window")]
    [InlineData(1L, -1L, 0L, "succeeded")]
    [InlineData(1L, 0L, -1L, "failedAttempts")]
    [Trait("Req", "REQ-307")]
    public void AWindowThatIsNotPositive_OrANegativeRecentCount_IsRefused(long windowTicks, long succeeded, long failedAttempts, string parameter)
    {
        var create = () => new JobCounts(DateTimeOffset.UnixEpoch, TimeSpan.FromTicks(windowTicks), Every(0), succeeded, failedAttempts);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(parameter);
    }

    private static Dictionary<JobState, long> Every(long count) => Enum.GetValues<JobState>().ToDictionary(s => s, _ => count);
}
