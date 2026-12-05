using Bellhop.Throttling;

namespace Bellhop.Tests.Throttling;

/// <summary>What a <see cref="RateLimit"/> accepts and which starts lie in its current window.</summary>
public sealed class RateLimitTests
{
    public static TheoryData<int, TimeSpan, RateLimitWindow, string> Invalid => new()
    {
        { 0, TimeSpan.FromSeconds(1), RateLimitWindow.Fixed, "limit" },
        { -1, TimeSpan.FromSeconds(1), RateLimitWindow.Fixed, "limit" },
        { 1, TimeSpan.Zero, RateLimitWindow.Fixed, "window" },
        { 1, TimeSpan.FromMilliseconds(-1), RateLimitWindow.Sliding, "window" },
        { 1, TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - 1), RateLimitWindow.Fixed, "window" },
        { 1, TimeSpan.FromMilliseconds(1.5), RateLimitWindow.Fixed, "window" },
        { 1, RateLimit.MaxWindow + TimeSpan.FromMilliseconds(1), RateLimitWindow.Sliding, "window" },
        { 1, TimeSpan.FromSeconds(1), (RateLimitWindow)2, "kind" },
    };

    [Theory]
    [Trait("Req", "INV-109")]
    [MemberData(nameof(Invalid))]
    public void AnInvalidLimit_IsRefused(int limit, TimeSpan window, RateLimitWindow kind, string parameter)
    {
        FluentActions.Invoking(() => new RateLimit(limit, window, kind))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(parameter);
    }

    [Theory]
    [Trait("Req", "INV-109")]
    [InlineData(1, 1L)]
    [InlineData(int.MaxValue, 30L * 24 * 60 * 60 * 1000)]
    public void TheBoundaryLimits_AreKept(int limit, long windowMilliseconds)
    {
        foreach (var kind in Enum.GetValues<RateLimitWindow>())
        {
            var rate = new RateLimit(limit, TimeSpan.FromMilliseconds(windowMilliseconds), kind);
            (rate.Limit, rate.Window, rate.Kind).Should().Be((limit, TimeSpan.FromMilliseconds(windowMilliseconds), kind));
        }
    }

    [Theory]
    [Trait("Req", "INV-109")]
    [InlineData(7_000)]
    [InlineData(60_000)]
    [InlineData(3_600_000)]
    public void AFixedWindow_StartsAtTheLastWholeMultipleOfItsLengthAfterTheEpoch(long windowMilliseconds)
    {
        var window = TimeSpan.FromMilliseconds(windowMilliseconds);
        var rate = new RateLimit(1, window, RateLimitWindow.Fixed);
        var boundary = DateTimeOffset.UnixEpoch + TimeSpan.FromTicks((ConformanceTime.Start.AddMinutes(17.3) - DateTimeOffset.UnixEpoch).Ticks / window.Ticks * window.Ticks);

        rate.WindowStart(boundary).Should().Be(boundary);
        rate.WindowStart(boundary + window - TimeSpan.FromTicks(1)).Should().Be(boundary);
        rate.WindowStart(boundary + window).Should().Be(boundary + window);
        rate.WindowStart(boundary - TimeSpan.FromTicks(1)).Should().Be(boundary - window);
    }

    [Fact]
    [Trait("Req", "INV-109")]
    public void ASlidingWindow_HoldsTheStartsInItsLengthUpToNow()
    {
        var now = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero).AddTicks(17);
        var rate = new RateLimit(1, TimeSpan.FromSeconds(10), RateLimitWindow.Sliding);

        rate.WindowStart(now).Should().Be(now - TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(1), "a start exactly one window ago has left it");
    }
}
