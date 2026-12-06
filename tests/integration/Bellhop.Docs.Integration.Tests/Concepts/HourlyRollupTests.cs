using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's misfire snippet: with both limits raised, a recurring hourly job catches up with one run for
/// each hour it missed.
/// </summary>
public sealed class HourlyRollupTests
{
    private static readonly DateTimeOffset _start = new(2026, 11, 20, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync(FakeTimeProvider clock) =>
        BellhopTestHarness.StartAsync(bellhop => bellhop.AddJob<HourlyRollup, HourlyRollupHandler>(), time: clock, ct: Ct);

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task TheRollup_IsStoredWithRunAllAndQueue_EachUpToTwentyFour()
    {
        await using var harness = await StartAsync(new FakeTimeProvider(_start));

        var stored = (await harness.Services.GetRequiredService<IRecurringJobManager>().ListAsync(Ct))
            .Should().ContainSingle(r => r.Name == "hourly-rollup").Subject;

        stored.MisfirePolicy.Should().Be(MisfirePolicy.RunAll);
        stored.MaxRunAllOccurrences.Should().Be(24);
        stored.OverlapPolicy.Should().Be(OverlapPolicy.Queue);
        stored.MaxQueuedOccurrences.Should().Be(24);
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task AfterFiveHoursWithNoTrigger_TheRollupRunsOnceForEachMissedHour()
    {
        var clock = new FakeTimeProvider(_start);
        await using var harness = await StartAsync(clock);

        // Nothing triggers while the clock jumps from 09:30 past five whole hours to 14:30, as when every node was down.
        clock.Advance(TimeSpan.FromHours(5));
        await harness.RunPendingAsync(Ct);

        harness.Jobs<HourlyRollup>().Should().HaveCount(5).And.OnlyContain(job => job.State == JobState.Succeeded);
    }
}
