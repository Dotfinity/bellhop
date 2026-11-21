using System.Text;
using Bellhop.Docs.Snippets.Operations;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bellhop.Docs.Tests.Operations;

/// <summary>
/// The production page's alerts example: the snippet's code rule and the configuration read from the page itself load
/// as the page says, the code's backlog rule replacing the configuration's.
/// </summary>
public sealed class AlertsTests
{
    private const string Section = "## Alerts";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-129")]
    public async Task TheSnippetAndTheConfigurationOnThePage_LoadBothRules_TheCodesBacklogReplacingTheConfigurations()
    {
        var page = Repository.Read("docs/production.md");
        var json = DocSnippets.ReadBlocks(page[page.IndexOf(Section, StringComparison.Ordinal)..])
            .First(block => block.Language == "json").Text;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        builder.Services.AddBellhop(Alerts.Register);
        using var host = builder.Build();

        await host.StartAsync(Ct);
        var store = host.Services.GetRequiredService<IJobStore>();
        NotificationRuleSet? published = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((published = await store.GetNotificationRulesAsync(Ct)) is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, Ct);
        }

        published!.Rules.Select(r => (r.Rule.Name, r.Rule.Trigger, r.Rule.Threshold, r.Rule.Channel, r.Origin, r.OverridesConfiguration)).Should().Equal(
            ("backlog", NotificationTrigger.QueueDepth, 500, "ops-pager", NotificationRuleOrigin.Code, true),
            ("dead-letters", NotificationTrigger.DeadLettered, (double?)null, "ops-mail", NotificationRuleOrigin.Configuration, false));
        published.Rules[0].Rule.Cooldown.Should().Be(TimeSpan.FromMinutes(30));
        await host.StopAsync(Ct);
    }
}
