using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The wait after each attempt of a notification delivery: from about 10 seconds up to 10 minutes, never shrinking, the
/// same sequence for any NotificationMaxAttempts, cut short or carried on at 10 minutes.
/// </summary>
public sealed class NotificationBackoffTests
{
    [Theory]
    [Trait("Req", "REQ-412")]
    [InlineData(1, 10)]
    [InlineData(2, 120)]
    [InlineData(3, 480)]
    [InlineData(4, 600)]
    [InlineData(5, 600)]
    [InlineData(19, 600)]
    [InlineData(20, 600)]
    public void TheWaitAfterAnAttempt_Is10Seconds_Then2Minutes_Then8Minutes_AndThen10MinutesForEveryLaterOne(int attempt, int seconds)
    {
        NotificationBackoff.After(attempt).Should().Be(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    [Trait("Req", "REQ-412")]
    public void TheDefaultFiveAttempts_SpanAbout20Minutes_TheirFirstGapAbout10Seconds_AndTheirLastAbout10Minutes()
    {
        var gaps = Gaps(BellhopOptions.DefaultNotificationMaxAttempts);

        gaps.Should().HaveCount(4, "five attempts have four gaps");
        gaps[0].Should().Be(TimeSpan.FromSeconds(10));
        gaps[^1].Should().Be(TimeSpan.FromMinutes(10));
        Sum(gaps).Should().Be(TimeSpan.FromMinutes(20) + TimeSpan.FromSeconds(10));
    }

    [Theory]
    [Trait("Req", "REQ-412")]
    [InlineData(1, 0)]
    [InlineData(2, 10)]
    [InlineData(3, 130)]
    [InlineData(5, 1210)]
    [InlineData(20, 1210 + (15 * 600))]
    public void AnOverriddenMax_KeepsTheSameSequence_CutShortOrCarriedOnAt10Minutes(int maxAttempts, int totalSeconds)
    {
        var gaps = Gaps(maxAttempts);

        gaps.Should().HaveCount(maxAttempts - 1);
        gaps.Should().Equal(Gaps(20).Take(maxAttempts - 1), "the sequence does not depend on the maximum");
        Sum(gaps).Should().Be(TimeSpan.FromSeconds(totalSeconds));
    }

    [Fact]
    [Trait("Req", "REQ-412")]
    public void TheWaits_NeverShrink_AndStayWithin10SecondsAnd10Minutes_UpToTheLargestMax()
    {
        var gaps = Gaps(20);

        gaps.Should().BeInAscendingOrder();
        gaps.Should().OnlyContain(g => g >= TimeSpan.FromSeconds(10) && g <= TimeSpan.FromMinutes(10));
    }

    private static List<TimeSpan> Gaps(int maxAttempts) => [.. Enumerable.Range(1, maxAttempts - 1).Select(NotificationBackoff.After)];

    private static TimeSpan Sum(IEnumerable<TimeSpan> gaps) => gaps.Aggregate(TimeSpan.Zero, (total, gap) => total + gap);
}
