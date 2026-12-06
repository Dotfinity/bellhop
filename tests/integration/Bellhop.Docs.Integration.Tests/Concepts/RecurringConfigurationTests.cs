using System.Text;
using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Scheduling;
using Bellhop.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's configuration example, read from the page itself, declares the nightly report as the page says:
/// with origin Configuration, Berlin's clock, the Skip policy and its window.
/// </summary>
public sealed class RecurringConfigurationTests
{
    private const string _section = "## Recurring jobs in configuration";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "REQ-232")]
    public async Task TheConfigurationOnThePage_DeclaresTheNightlyReport_WithOriginConfiguration_AndItsSettings()
    {
        var page = Repository.Read("docs/concepts.md");
        var json = DocSnippets.ReadBlocks(page[page.IndexOf(_section, StringComparison.Ordinal)..])
            .First(block => block.Language == "json").Text;
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<NightlyReport, NightlyReportHandler>(),
            services => services.AddSingleton<IConfiguration>(configuration),
            time: clock,
            ct: Ct);
        var manager = harness.Services.GetRequiredService<IRecurringJobManager>();

        var stored = (await manager.ListAsync(Ct)).Should().ContainSingle(r => r.Name == "nightly-report").Subject;

        (stored.Origin, stored.JobName, stored.Schedule, stored.TimeMode, stored.TimeZone, stored.MisfirePolicy).Should().Be(
            (RecurringJobOrigin.Configuration, "nightly-report", "0 2 * * *", TimeMode.Local, "Europe/Berlin", MisfirePolicy.Skip));
        stored.ActiveFrom.Should().Be(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        stored.NextRunAt.Should().Be(new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero), "02:00 winter time in Berlin, UTC+1, on the window's first night");
    }
}
