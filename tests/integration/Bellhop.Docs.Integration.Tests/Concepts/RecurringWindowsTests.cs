using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Scheduling;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>The concepts page's validity-window snippet stores the year-end report with its window, next due on its first night.</summary>
public sealed class RecurringWindowsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "INV-202")]
    public async Task TheYearEndReport_IsStoredWithItsWindow_AndFirstRunsOnTheFirstNightOfDecember()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<NightlyReport, NightlyReportHandler>();
                RecurringWindows.Register(bellhop);
            },
            time: clock,
            ct: Ct);
        var manager = harness.Services.GetRequiredService<IRecurringJobManager>();

        var stored = (await manager.ListAsync(Ct)).Should().ContainSingle(r => r.Name == "year-end-report").Subject;

        stored.ActiveFrom.Should().Be(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        stored.ActiveUntil.Should().Be(new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero));
        stored.NextRunAt.Should().Be(new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero), "no night of November is in the window");
        (await manager.GetNextOccurrencesAsync("year-end-report", 40, Ct)).Should().HaveCount(31, "one run for each night of December");
    }
}
