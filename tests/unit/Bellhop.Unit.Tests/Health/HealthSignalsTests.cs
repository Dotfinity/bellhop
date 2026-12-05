using Bellhop.Health;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Health;

/// <summary>
/// What the worker reports for the health check: its loops' failed passes in a row, and its failed attempts and dead
/// letters within sliding windows on the node's clock, against the default and configured thresholds.
/// </summary>
public sealed class HealthSignalsTests
{
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    [Theory]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-34")]
    [InlineData(100, false)]
    [InlineData(101, true)]
    public void DefaultDeadLetterThreshold_IsExceededByMoreThan100DeadLettersIn15Minutes(int deadLetters, bool exceeded)
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var signals = Signals(new BellhopOptions(), clock);

        for (var i = 0; i < deadLetters; i++)
        {
            signals.JobDeadLettered();
            clock.Advance(TimeSpan.FromMinutes(15) / 200);
        }

        signals.DeadLettersExceeded().Should().Be(exceeded);
        signals.FailuresExceeded().Should().BeFalse("a dead letter the worker reports is counted as a failed attempt where it fails");
    }

    [Theory]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-34")]
    [InlineData(50, false)]
    [InlineData(51, true)]
    public void DefaultFailureThreshold_IsExceededByMoreThan50FailedAttemptsIn5Minutes(int failures, bool exceeded)
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var signals = Signals(new BellhopOptions(), clock);

        for (var i = 0; i < failures; i++)
        {
            signals.AttemptFailed();
            clock.Advance(TimeSpan.FromMinutes(5) / 100);
        }

        signals.FailuresExceeded().Should().Be(exceeded);
        signals.DeadLettersExceeded().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-47")]
    public void DeadLetter_CountsUntilTheWindowHasPassedSinceIt()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var signals = Signals(new BellhopOptions { DeadLetterGrowthThreshold = 10, DeadLetterGrowthWindow = TimeSpan.FromMinutes(5) }, clock);
        signals.JobDeadLettered();
        clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 10; i++)
        {
            signals.JobDeadLettered();
        }

        clock.Advance(TimeSpan.FromMinutes(4) - _tick);
        signals.DeadLettersExceeded().Should().BeTrue("11 jobs were dead-lettered within the last 5 minutes");

        clock.Advance(_tick);
        signals.DeadLettersExceeded().Should().BeFalse("5 minutes have passed since the first, so 10 remain in the window");
    }

    [Fact]
    [Trait("Req", "REQ-48")]
    public void FailedAttempt_CountsUntilTheWindowHasPassedSinceIt()
    {
        var clock = new FakeTimeProvider(ConformanceTime.Start);
        var signals = Signals(new BellhopOptions { FailureThreshold = 5, FailureWindow = TimeSpan.FromMinutes(1) }, clock);
        for (var i = 0; i < 6; i++)
        {
            signals.AttemptFailed();
        }

        clock.Advance(TimeSpan.FromMinutes(1) - _tick);
        signals.FailuresExceeded().Should().BeTrue("6 attempts failed within the last minute");

        clock.Advance(_tick);
        signals.FailuresExceeded().Should().BeFalse("a minute has passed since all of them");

        signals.AttemptFailed();
        signals.FailuresExceeded().Should().BeFalse("only one attempt failed within the window");
    }

    [Fact]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-48")]
    public void ZeroThreshold_IsExceededByOneEvent()
    {
        var signals = Signals(new BellhopOptions { FailureThreshold = 0, DeadLetterGrowthThreshold = 0 }, new FakeTimeProvider(ConformanceTime.Start));

        (signals.FailuresExceeded(), signals.DeadLettersExceeded()).Should().Be((false, false));

        signals.AttemptFailed();
        signals.JobDeadLettered();

        (signals.FailuresExceeded(), signals.DeadLettersExceeded()).Should().Be((true, true));
    }

    [Fact]
    [Trait("Req", "REQ-30")]
    public void Loop_IsStalledFromItsThirdFailedPassInARow_AndOneSuccessEndsIt()
    {
        var signals = Signals(new BellhopOptions(), new FakeTimeProvider(ConformanceTime.Start));

        signals.Claims.PassFailed();
        signals.Claims.PassFailed();
        signals.StalledLoops().Should().BeEmpty("two failures in a row may still be a blip");

        signals.Claims.PassFailed();
        signals.StalledLoops().Should().ContainSingle().Which.Should().BeSameAs(signals.Claims);

        signals.Claims.PassFailed();
        signals.Promotion.PassFailed();
        signals.StalledLoops().Should().ContainSingle("the promotion has failed once");

        signals.Claims.PassSucceeded();
        signals.StalledLoops().Should().BeEmpty();

        signals.Claims.PassFailed();
        signals.Claims.PassFailed();
        signals.StalledLoops().Should().BeEmpty("the success started the count again");
    }

    [Fact]
    [Trait("Req", "REQ-30")]
    public void Promotion_StallsByTheSameRule()
    {
        var signals = Signals(new BellhopOptions(), new FakeTimeProvider(ConformanceTime.Start));

        for (var i = 0; i < StallWatch.StalledAfterFailedPasses; i++)
        {
            signals.Promotion.PassFailed();
        }

        signals.StalledLoops().Should().ContainSingle().Which.Should().BeSameAs(signals.Promotion);
    }

    [Fact]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-47")]
    public void ManyThreadsReportingAtOnce_LoseNoEvent()
    {
        var signals = Signals(new BellhopOptions { FailureThreshold = 3999, DeadLetterGrowthThreshold = 3999 }, new FakeTimeProvider(ConformanceTime.Start));

        Parallel.For(0, 4000, new ParallelOptions { CancellationToken = TestContext.Current.CancellationToken }, i =>
        {
            signals.AttemptFailed();
            signals.JobDeadLettered();
            _ = signals.FailuresExceeded();
        });

        (signals.FailuresExceeded(), signals.DeadLettersExceeded()).Should().Be((true, true), "all 4000 of each were counted");
    }

    private static HealthSignals Signals(BellhopOptions options, TimeProvider clock) => new(Options.Create(options), clock);
}
