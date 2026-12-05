using Bellhop.Http;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Defining notification channels: in code with AddChannel, which refuses a channel that is not valid and a duplicate
/// name; in configuration section Bellhop:Notifications:Channels, read once at start, where a channel that is not valid
/// fails the start before the store is touched, naming the channel and never its URL; a channel defined in both is the
/// code's, as a whole. Also the node-wide NotificationMaxAttempts option, from 1 to 20, and NotificationMaxDeliveriesPerCooldown,
/// from 1 to 1000.
/// </summary>
public sealed class NotificationChannelTests
{
    private const string _section = "Bellhop:Notifications:Channels";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, NotificationChannel, string> InvalidChannels => new()
    {
        { "blank name", Webhook() with { Name = "  " }, "The notification channel \"  \" has a name no store can keep: The text is empty or white space." },
        { "control in name", Webhook() with { Name = "ops\n" }, "The notification channel \"ops\\u000a\" has a name no store can keep: The text starts or ends with white space." },
        { "long name", Webhook() with { Name = new string('n', 201) }, "has a name no store can keep: The text is 201 characters long; at most 200 are allowed." },
        { "undefined type", Webhook() with { Type = (NotificationChannelType)9 }, "has the type 9, which is not one of Webhook, Slack, Teams, Logger." },
        { "no url", Webhook() with { Url = null }, "has no Url: set it to the Webhook webhook's URL, an absolute http or https URL." },
        { "relative url", Webhook() with { Url = new Uri("/hooks/ops", UriKind.Relative) }, "has a Url that is not an absolute http or https URL." },
        { "ftp url", Webhook() with { Url = new Uri("ftp://hooks.example.com/ops") }, "has a Url that is not an absolute http or https URL." },
        { "file url", Webhook() with { Url = new Uri("file:///etc/hooks") }, "has a Url that is not an absolute http or https URL." },
        { "long url", Webhook() with { Url = LongUrl(NotificationChannel.MaxUrlLength + 1) }, "has a Url of 2049 characters; at most 2048 are allowed." },
        { "user info", Webhook() with { Url = new Uri("https://ops@hooks.example.com/ops") }, "has a Url with user information." },
        { "blank client", Webhook() with { ClientName = " " }, "has no ClientName: leave it out for the \"Bellhop\" client" },
        { "logger with url", new() { Name = "ops", Type = NotificationChannelType.Logger, Url = new Uri("https://hooks.example.com/ops") }, "has a Url, which the Logger channel does not read: leave it out." },
        { "logger with client", new() { Name = "ops", Type = NotificationChannelType.Logger, ClientName = "hooks" }, "has a ClientName, which the Logger channel does not read: leave it out." },
    };

    public static TheoryData<string, Dictionary<string, string?>, string> InvalidConfiguredChannels => new()
    {
        { "no type", Settings(("Url", "https://hooks.example.com/ops")), "has no Type: set it to one of Webhook, Slack, Teams, Logger." },
        { "numeric type", Settings(("Type", "1"), ("Url", "https://hooks.example.com/ops")), "has the Type \"1\", which is not one of Webhook, Slack, Teams, Logger." },
        { "combined type", Settings(("Type", "Slack,Teams"), ("Url", "https://hooks.example.com/ops")), "has the Type \"Slack,Teams\", which is not one of" },
        { "unknown type", Settings(("Type", "Email"), ("Url", "https://hooks.example.com/ops")), "has the Type \"Email\", which is not one of" },
        { "unknown key", Settings(("Type", "Slack"), ("Url", "https://hooks.example.com/ops"), ("Channel", "#ops")), "has the setting \"Channel\", which Bellhop does not read." },
        { "nested key", Settings(("Type", "Webhook"), ("Url", "https://hooks.example.com/ops"), ("Headers:Authorization", "Bearer x")), "has the setting \"Headers:Authorization\", which Bellhop does not read." },
        { "logger with url", Settings(("Type", "Logger"), ("Url", "https://hooks.example.com/ops")), "has a Url, which the Logger channel does not read: leave it out." },
        { "logger with client", Settings(("Type", "Logger"), ("ClientName", "hooks")), "has a ClientName, which the Logger channel does not read: leave it out." },
        { "missing url", Settings(("Type", "Teams")), "has no Url: set it to the Teams webhook's URL, an absolute http or https URL." },
        { "bad scheme", Settings(("Type", "Slack"), ("Url", "ftp://hooks.example.com/ops")), "has a Url that is not an absolute http or https URL." },
        { "relative url", Settings(("Type", "Slack"), ("Url", "hooks/ops")), "has a Url that is not an absolute http or https URL." },
        { "too long", Settings(("Type", "Webhook"), ("Url", LongUrl(NotificationChannel.MaxUrlLength + 1).OriginalString)), "has a Url of 2049 characters; at most 2048 are allowed." },
        { "user info", Settings(("Type", "Webhook"), ("Url", "https://ops:hunter2@hooks.example.com/ops")), "has a Url with user information." },
    };

    private static NotificationChannel Webhook() => new() { Name = "ops", Type = NotificationChannelType.Webhook, Url = new Uri("https://hooks.example.com/ops") };

    private static Uri LongUrl(int length)
    {
        const string start = "https://hooks.example.com/";
        return new Uri(start + new string('p', length - start.Length));
    }

    private static Dictionary<string, string?> Settings(params (string Key, string Value)[] settings) =>
        settings.ToDictionary(s => $"{_section}:ops:{s.Key}", s => (string?)s.Value);

    private static void AddChannels(params NotificationChannel[] channels) =>
        HostingTesting.Builder().Services.AddBellhop(b => b.AddAlerts(a =>
        {
            foreach (var channel in channels)
            {
                a.AddChannel(channel);
            }
        }));

    private static JobNode Node(IDictionary<string, string?>? configuration, Action<BellhopAlertsBuilder>? alerts = null, Action<BellhopBuilder>? configure = null) =>
        JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)), client: false, configuration: configuration, configure: b =>
        {
            b.AddAlerts(alerts);
            configure?.Invoke(b);
        });

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "TECH-118")]
    public async Task ChannelsOfEveryTypeDefinedInCode_AreTheNodesChannels_ByNameIgnoringCase()
    {
        NotificationChannel[] channels =
        [
            new() { Name = "hook", Type = NotificationChannelType.Webhook, Url = new Uri("http://hooks.example.com/a") },
            new() { Name = "Slack", Type = NotificationChannelType.Slack, Url = new Uri("https://hooks.slack.com/services/T0/B0/x") },
            new() { Name = "teams", Type = NotificationChannelType.Teams, Url = LongUrl(NotificationChannel.MaxUrlLength) },
            new() { Name = "log", Type = NotificationChannelType.Logger },
        ];
        await using var harness = await ChannelHarness.StartAsync(channels, []);

        harness.Duty.Channels.Values.Should().BeEquivalentTo(channels);
        (harness.Duty.Channels["HOOK"], harness.Duty.Channels["slack"]).Should().Be((channels[0], channels[1]));
        channels.Select(c => c.ClientName).Should().AllBe(HttpRequestJob.DefaultClientName);
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-118")]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(InvalidChannels))]
    public void AChannelInCodeThatIsNotValid_IsRefusedByAddChannel_SayingWhatIsWrong(string because, NotificationChannel channel, string problem)
    {
        var refused = FluentActions.Invoking(() => AddChannels(channel)).Should().Throw<ArgumentException>(because).Which;

        refused.ParamName.Should().Be("channel");
        refused.Message.Should().StartWith("The notification channel \"").And.Contain(problem);
        refused.Message.Should().NotContain("hooks.example.com/ops", "the URL is never quoted");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    public void AChannelNamedTwiceInCode_IgnoringCase_IsRefused_AndNullIsRefused()
    {
        FluentActions.Invoking(() => AddChannels(Webhook(), Webhook() with { Name = "OPS", Type = NotificationChannelType.Slack }))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("AddChannel was called twice for the notification channel \"OPS\"; channel names are unique, ignoring case, so define it once.");
        FluentActions.Invoking(() => AddChannels([null!])).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("channel");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "TECH-118")]
    public async Task ChannelsInConfiguration_AreRead_TypeByNameIgnoringCase_UrlAndClientNameTrimmed()
    {
        var node = Node(
            new Dictionary<string, string?>
            {
                [$"{_section}:hook:Type"] = "webhook",
                [$"{_section}:hook:Url"] = " https://hooks.example.com/a?x=1 ",
                [$"{_section}:hook:ClientName"] = " hooks ",
                [$"{_section}:slack:type"] = "SLACK",
                [$"{_section}:slack:url"] = "https://hooks.slack.com/services/T0/B0/x",
                [$"{_section}:log:Type"] = "Logger",
                [$"{_section}:empty-client:Type"] = "Teams",
                [$"{_section}:empty-client:Url"] = "https://example.webhook.office.com/w",
                [$"{_section}:empty-client:ClientName"] = "",
            },
            configure: b => b.Services.AddHttpClient("hooks").UseForBellhopHttpJobs());
        await using (node)
        {
            await node.Host.StartAsync(Ct);

            node.Host.Services.GetRequiredService<NotificationDuty>().Channels.Values.Should().BeEquivalentTo(new NotificationChannel[]
            {
                new() { Name = "hook", Type = NotificationChannelType.Webhook, Url = new Uri("https://hooks.example.com/a?x=1"), ClientName = "hooks" },
                new() { Name = "slack", Type = NotificationChannelType.Slack, Url = new Uri("https://hooks.slack.com/services/T0/B0/x") },
                new() { Name = "log", Type = NotificationChannelType.Logger },
                new() { Name = "empty-client", Type = NotificationChannelType.Teams, Url = new Uri("https://example.webhook.office.com/w") },
            });
        }
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-118")]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(InvalidConfiguredChannels))]
    public async Task AConfiguredChannelThatIsNotValid_FailsTheStart_BeforeTheStoreIsTouched_NamingTheChannelButNotItsUrl(
        string because, Dictionary<string, string?> configuration, string problem)
    {
        var node = Node(configuration);
        await using (node)
        {
            var failure = (await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>(because)).Which;

            failure.Message.Should().StartWith($"Bellhop's notification channels are not defined correctly: The notification channel \"ops\" in configuration section {_section} ")
                .And.Contain(problem);
            failure.Message.Should().NotContain("hooks.example.com/ops").And.NotContain("hunter2");
            node.Store.SchemaReads.Should().Be(0, "the channels are checked before the store is touched");
        }
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    public async Task EveryConfiguredChannelThatIsNotValid_IsNamedInTheOneStartFailure()
    {
        var node = Node(new Dictionary<string, string?>
        {
            [$"{_section}:first:Type"] = "Pager",
            [$"{_section}:good:Type"] = "Logger",
            [$"{_section}:second:Type"] = "Slack",
        });
        await using (node)
        {
            var failure = (await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()).Which;

            failure.Message.Should().Contain("The notification channel \"first\" in configuration section Bellhop:Notifications:Channels has the Type \"Pager\"")
                .And.Contain("The notification channel \"second\" in configuration section Bellhop:Notifications:Channels has no Url")
                .And.NotContain("\"good\"");
        }
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-113")]
    public async Task AChannelInCode_ReplacesTheConfiguredOneOfTheSameNameIgnoringCase_AsAWhole_SoTheDeliveryGoesWhereTheCodeSays()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var configuredClient = new RecordingDelegatingHandler();
        var code = ChannelHarness.Channel("OPS", NotificationChannelType.Webhook, server.Url("/from-code"));
        await using var harness = await ChannelHarness.StartAsync(
            [code],
            [ChannelHarness.Rule("alerts", "ops")],
            ["127.0.0.1"],
            configure: b => b.Services.AddHttpClient("configured").AddHttpMessageHandler(() => configuredClient).UseForBellhopHttpJobs(),
            configuration: new Dictionary<string, string?>
            {
                [$"{_section}:ops:Type"] = "Slack",
                [$"{_section}:ops:Url"] = server.Url("/from-configuration").ToString(),
                [$"{_section}:ops:ClientName"] = "configured",
                [$"{_section}:other:Type"] = "Logger",
            });

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        harness.Duty.Channels.Values.Should().BeEquivalentTo([code, new NotificationChannel { Name = "other", Type = NotificationChannelType.Logger }]);
        delivery.State.Should().Be(NotificationDeliveryState.Sent);
        var request = server.Requests.Should().ContainSingle().Subject;
        request.Target.Should().Be("/from-code");
        request.Body.Should().StartWith("{\"deliveryId\":", "the code's type, not the configuration's Slack");
        configuredClient.Requests.Should().BeEmpty("the configured client is not kept: the code's channel replaces it as a whole");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    public async Task TheConfiguredChannels_AreReadOnceAtStart_SoAReloadChangesNone()
    {
        var configuration = new ReloadableConfiguration(new Dictionary<string, string?>
        {
            [$"{_section}:ops:Type"] = "Slack",
            [$"{_section}:ops:Url"] = "https://hooks.slack.com/services/T0/B0/first",
        });
        var node = Node(null);
        ((IConfigurationBuilder)node.Host.Services.GetRequiredService<IConfiguration>()).Add(configuration);
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            var duty = node.Host.Services.GetRequiredService<NotificationDuty>();
            var before = duty.Channels["ops"];

            configuration.Reload(new Dictionary<string, string?>
            {
                [$"{_section}:ops:Type"] = "Teams",
                [$"{_section}:ops:Url"] = "https://example.webhook.office.com/second",
                [$"{_section}:new:Type"] = "Logger",
            });

            duty.Channels.Values.Should().Equal(before);
            before.Should().Be(new NotificationChannel { Name = "ops", Type = NotificationChannelType.Slack, Url = new Uri("https://hooks.slack.com/services/T0/B0/first") });
        }
    }

    [Theory]
    [Trait("Req", "REQ-412")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(21)]
    public async Task ANotificationMaxAttemptsOutsideOneToTwenty_FailsTheStart_InConfigurationOrCode(int attempts)
    {
        using var configured = HostingTesting.Build(b => b.AddAlerts(), new Dictionary<string, string?> { ["Bellhop:NotificationMaxAttempts"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        using var inCode = HostingTesting.Build(b => b.AddAlerts().Configure(o => o.NotificationMaxAttempts = attempts));
        var message = $"Bellhop:NotificationMaxAttempts is {attempts}; it must be from 1 to 20. Give a whole number, or remove it for the default of 5.*";

        await FluentActions.Awaiting(() => configured.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
        await FluentActions.Awaiting(() => inCode.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Theory]
    [Trait("Req", "REQ-412")]
    [InlineData("1", 1)]
    [InlineData("20", 20)]
    [InlineData(null, 5)]
    public async Task ANotificationMaxAttemptsFromOneToTwenty_IsAccepted_AndFiveIsTheDefault(string? configured, int expected)
    {
        using var host = HostingTesting.Build(
            b => b.AddAlerts(),
            configured is null ? null : new Dictionary<string, string?> { ["Bellhop:NotificationMaxAttempts"] = configured });

        await host.StartAsync(Ct);
        try
        {
            host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.NotificationMaxAttempts.Should().Be(expected);
        }
        finally
        {
            await host.StopAsync(Ct);
        }
    }

    [Theory]
    [Trait("Req", "REQ-413")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    [InlineData(int.MaxValue)]
    public async Task ANotificationMaxDeliveriesPerCooldownOutsideOneToAThousand_FailsTheStart_InConfigurationOrCode(int cap)
    {
        using var configured = HostingTesting.Build(
            b => b.AddAlerts(), new Dictionary<string, string?> { ["Bellhop:NotificationMaxDeliveriesPerCooldown"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        using var inCode = HostingTesting.Build(b => b.AddAlerts().Configure(o => o.NotificationMaxDeliveriesPerCooldown = cap));
        var message = $"Bellhop:NotificationMaxDeliveriesPerCooldown is {cap}; it must be from 1 to 1000. Give a whole number, or remove it for the default of 10.*";

        await FluentActions.Awaiting(() => configured.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
        await FluentActions.Awaiting(() => inCode.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Theory]
    [Trait("Req", "REQ-413")]
    [InlineData("1", 1)]
    [InlineData("3", 3)]
    [InlineData("1000", 1000)]
    [InlineData(null, 10)]
    public async Task ANotificationMaxDeliveriesPerCooldownFromOneToAThousand_IsAccepted_AndTenIsTheDefault(string? configured, int expected)
    {
        using var host = HostingTesting.Build(
            b => b.AddAlerts(),
            configured is null ? null : new Dictionary<string, string?> { ["Bellhop:NotificationMaxDeliveriesPerCooldown"] = configured });

        await host.StartAsync(Ct);
        try
        {
            host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.NotificationMaxDeliveriesPerCooldown.Should().Be(expected);
        }
        finally
        {
            await host.StopAsync(Ct);
        }

        new BellhopOptions().NotificationMaxDeliveriesPerCooldown.Should().Be(BellhopOptions.DefaultNotificationMaxDeliveriesPerCooldown).And.Be(10);
    }
}
