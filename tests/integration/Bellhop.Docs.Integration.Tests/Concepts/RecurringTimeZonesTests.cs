using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Scheduling;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>The concepts page's time-zone snippet declares a recurring job on Berlin's clock, as stored.</summary>
public sealed class RecurringTimeZonesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task TheNightlyReport_IsStoredInLocalTime_InEuropeBerlin_AndRunsAtTwoInTheMorningThere()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<NightlyReport, NightlyReportHandler>();
                RecurringTimeZones.Register(bellhop);
            },
            time: clock,
            ct: Ct);
        var manager = harness.Services.GetRequiredService<IRecurringJobManager>();

        var stored = (await manager.ListAsync(Ct)).Should().ContainSingle(r => r.Name == "nightly-report").Subject;

        stored.Schedule.Should().Be("0 2 * * *");
        stored.TimeMode.Should().Be(TimeMode.Local);
        stored.TimeZone.Should().Be("Europe/Berlin");
        stored.NextRunAt.Should().Be(new DateTimeOffset(2026, 7, 2, 0, 0, 0, TimeSpan.Zero), "02:00 summer time in Berlin, UTC+2");
    }
}
