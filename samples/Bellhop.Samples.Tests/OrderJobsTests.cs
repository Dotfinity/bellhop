using Bellhop.Jobs;
using Bellhop.Samples.Jobs;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Samples.Tests;

/// <summary>
/// The jobs library's jobs, run by the test harness: jobs run only when the test calls RunPendingAsync or
/// AdvanceTimeAsync, and the clock moves only when the test moves it.
/// </summary>
public sealed class OrderJobsTests
{
    private readonly RecordingOrderNotifier _notifier = new();

    [Fact]
    [Trait("Req", "NFR-27")]
    public async Task EnqueuingAnOrderConfirmation_SendsTheConfirmationOfThatOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await StartAsync(new FakeTimeProvider(), ct);
        var orderId = Guid.NewGuid();

        await harness.Client.EnqueueAsync(new SendOrderConfirmation(orderId), ct: ct);
        await harness.RunPendingAsync(ct);

        _notifier.Confirmations.Should().Equal(orderId);
        harness.Jobs<SendOrderConfirmation>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-27")]
    public async Task AConfirmationThatFails_IsSentByTheRetry_WhenItsDelayHasPassed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await StartAsync(new FakeTimeProvider(), ct);
        _notifier.FailNextConfirmations(1);
        var orderId = Guid.NewGuid();

        var enqueued = await harness.Client.EnqueueAsync(new SendOrderConfirmation(orderId), ct: ct);
        await harness.RunPendingAsync(ct);

        // The failure is not thrown at the test: the job waits for its retry, with the exception in its history.
        var failed = await harness.Client.GetAsync(enqueued.JobId, ct);
        failed!.State.Should().Be(JobState.Failed);
        _notifier.Confirmations.Should().BeEmpty();

        await harness.AdvanceTimeAsync(failed.RetryAt!.Value - harness.Time.GetUtcNow(), ct);

        var retried = await harness.Client.GetAsync(enqueued.JobId, ct);
        retried!.State.Should().Be(JobState.Succeeded);
        retried.Attempt.Should().Be(2);
        _notifier.Confirmations.Should().Equal(orderId);
    }

    [Fact]
    [Trait("Req", "NFR-27")]
    public async Task TheDailySalesSummary_RunsAtSixUtcEachDay_AndReportsThePreviousDay()
    {
        var ct = TestContext.Current.CancellationToken;
        var midnight = new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero);
        await using var harness = await StartAsync(new FakeTimeProvider(midnight), ct);

        await harness.AdvanceTimeAsync(TimeSpan.FromHours(6) - TimeSpan.FromSeconds(1), ct);

        _notifier.SalesSummaries.Should().BeEmpty("it is not 06:00 yet");

        await harness.AdvanceTimeAsync(TimeSpan.FromSeconds(1), ct);

        _notifier.SalesSummaries.Should().Equal(new DateOnly(2026, 3, 1));

        await harness.AdvanceTimeAsync(TimeSpan.FromDays(1), ct);

        _notifier.SalesSummaries.Should().Equal(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 2));
    }

    // As the worker service registers them, with the test's notifier in place of the application's.
    private Task<BellhopTestHarness> StartAsync(FakeTimeProvider time, CancellationToken ct) =>
        BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJobsFromAssemblyContaining<SendOrderConfirmation>(),
            services => services.AddSingleton<IOrderNotifier>(_notifier),
            time,
            ct);
}
