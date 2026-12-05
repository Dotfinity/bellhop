using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Webhook channels send through named HttpClient registrations from Microsoft.Extensions.Http: the one a channel names,
/// opted in with UseForBellhopHttpJobs, with every handler of it, or the default one AddAlerts registers on its own. A
/// name that is not opted in fails the start. No vendor package is referenced.
/// </summary>
public sealed class ChannelHttpClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<NotificationChannelType> WebhookTypes =>
        [.. Enum.GetValues<NotificationChannelType>().Where(t => t != NotificationChannelType.Logger)];

    [Theory]
    [Trait("Req", "TECH-113")]
    [Trait("Req", "INV-404")]
    [Trait("Req", "REQ-407")]
    [MemberData(nameof(WebhookTypes))]
    public async Task AWebhookChannel_SendsThroughTheRegistrationItNames_AndEveryHandlerOfIt_WhichAloneAddsCredentials(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var signing = new RecordingDelegatingHandler { Stamp = r => r.Headers.TryAddWithoutValidation("X-Hook-Signature", "from-the-registration") };
        var url = server.Url("/hook");
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", type, url, "hooks")],
            [ChannelHarness.Rule("alerts", "hook")],
            ["127.0.0.1"],
            configure: b => b.Services.AddHttpClient("hooks").AddHttpMessageHandler(() => signing).UseForBellhopHttpJobs());

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Sent, 1));
        var passed = signing.Requests.Should().ContainSingle("the request passed the registration's handler").Subject;
        (passed.Method, passed.Url, passed.ContentType).Should().Be(("POST", url, "application/json; charset=utf-8"));
        var arrived = server.Requests.Should().ContainSingle().Subject;
        (arrived.Headers["X-Hook-Signature"], arrived.Body).Should().Be(("from-the-registration", passed.Body!));
    }

    [Theory]
    [Trait("Req", "TECH-113")]
    [Trait("Req", "REQ-407")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelWithNoClientName_SendsThroughTheDefaultRegistration_ThatAddAlertsRegisters_WithOrWithoutHttpJobs(bool httpJobs)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await ChannelHarness.StartAsync(
            [new NotificationChannel { Name = "hook", Type = NotificationChannelType.Webhook, Url = server.Url("/hook") }],
            [ChannelHarness.Rule("alerts", "hook")],
            ["127.0.0.1"],
            configure: b =>
            {
                if (httpJobs)
                {
                    b.AddHttpJobs();
                }
            });

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Sent, 1));
        server.Requests.Should().ContainSingle();
        harness.Duty.Channels["hook"].ClientName.Should().Be(HttpRequestJob.DefaultClientName);
        harness.Node.Host.Services.GetRequiredService<IHttpClientFactory>().Should().NotBeNull();
        harness.Node.Logs.Entries.Should().NotContain(
            e => e.Category.StartsWith("System.Net.Http.HttpClient.", StringComparison.Ordinal), "the default registration has the factory's own logging removed");
    }

    [Fact]
    [Trait("Req", "TECH-113")]
    public async Task AddHttpJobsAfterAddAlerts_DoesNotRegisterTheDefaultClientAgain_SoTheApplicationsChangeToItInBetweenIsKept()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var transport = new RecordingHttpHandler();
        await using var harness = await ChannelHarness.StartAsync(
            [new NotificationChannel { Name = "hook", Type = NotificationChannelType.Webhook, Url = server.Url("/hook") }],
            [ChannelHarness.Rule("alerts", "hook")],
            ["127.0.0.1"],
            configure: b =>
            {
                b.Services.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
                b.AddHttpJobs();
            });

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, transport.Count, server.Connections).Should().Be((NotificationDeliveryState.Sent, 1, 0), "the application's primary handler, set last, is the one used");
    }

    [Theory]
    [Trait("Req", "TECH-113")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelInCode_WhoseClientIsNotOptedIn_FailsTheStart_NamingTheChannelAndTheClient_BeforeTheStoreIsTouched(bool registered)
    {
        var node = JobNode.Create(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            client: false,
            configure: b =>
            {
                b.AddAlerts(a => a.AddChannel(ChannelHarness.Channel("hook", NotificationChannelType.Slack, new Uri("https://hooks.slack.com/services/T0/B0/secret-path"), "nope")));
                if (registered)
                {
                    b.Services.AddHttpClient("nope");
                }
            });
        await using (node)
        {
            var failure = (await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()).Which;

            failure.Message.Should().Be(
                "Bellhop's notification channels are not defined correctly: The notification channel \"hook\" sends through the HttpClient " +
                "registration \"nope\", which is not opted in for Bellhop's outbound requests. Register it with " +
                "services.AddHttpClient(name).UseForBellhopHttpJobs(), or leave ClientName out for the \"Bellhop\" client that AddAlerts registers.");
            node.Store.SchemaReads.Should().Be(0);
        }
    }

    [Fact]
    [Trait("Req", "TECH-113")]
    public async Task AConfiguredChannel_WhoseClientIsNotOptedIn_FailsTheStart_NamingItsSection()
    {
        var node = JobNode.Create(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            client: false,
            configure: b => b.AddAlerts(),
            configuration: new Dictionary<string, string?>
            {
                ["Bellhop:Notifications:Channels:teams:Type"] = "Teams",
                ["Bellhop:Notifications:Channels:teams:Url"] = "https://example.webhook.office.com/workflows/secret-path",
                ["Bellhop:Notifications:Channels:teams:ClientName"] = "teams-client",
            });
        await using (node)
        {
            var failure = (await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()).Which;

            failure.Message.Should().Contain(
                "The notification channel \"teams\" in configuration section Bellhop:Notifications:Channels sends through the HttpClient registration \"teams-client\"");
            failure.Message.Should().NotContain("secret-path");
            node.Store.SchemaReads.Should().Be(0);
        }
    }

    [Fact]
    [Trait("Req", "TECH-113")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    public void TheCore_ReferencesNoSlackTeamsOrOtherVendorPackage_OnlyTheMicrosoftExtensionsItDid_AndConstructsNoHttpClient()
    {
        var references = typeof(IJob).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        references.Where(name => name.StartsWith("Microsoft.", StringComparison.Ordinal)).Should().BeEquivalentTo(
            "Microsoft.Extensions.Configuration",
            "Microsoft.Extensions.Configuration.Abstractions",
            "Microsoft.Extensions.Configuration.Binder",
            "Microsoft.Extensions.DependencyInjection.Abstractions",
            "Microsoft.Extensions.Diagnostics.HealthChecks",
            "Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions",
            "Microsoft.Extensions.Hosting.Abstractions",
            "Microsoft.Extensions.Http",
            "Microsoft.Extensions.Logging.Abstractions",
            "Microsoft.Extensions.Options",
            "Microsoft.Extensions.Primitives");
        references.Where(name => !name.StartsWith("Microsoft.", StringComparison.Ordinal))
            .Should().OnlyContain(name => name.StartsWith("System.", StringComparison.Ordinal) || name == "netstandard");
        references.Should().NotContain(name =>
            name.Contains("Slack", StringComparison.OrdinalIgnoreCase) || name.Contains("Teams", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AdaptiveCards", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft.Graph", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.Bot", StringComparison.Ordinal));
        CoreAssembly.ReferencedMembers().Should().NotContain("System.Net.Http.HttpClient..ctor", "clients come from IHttpClientFactory");
    }
}
