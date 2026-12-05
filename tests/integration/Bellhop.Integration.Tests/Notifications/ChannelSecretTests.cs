using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// A webhook URL lets anyone who holds it post, so it is a secret: with a canary in its path and query, no log entry at
/// any level, no exception, no stored error, no channel's ToString and no start failure carries it, whatever comes of
/// the delivery (sent, retried, failed, refused, timed out or unreachable). The host may appear.
/// </summary>
/// <remarks>
/// The default registration has Microsoft.Extensions.Http's own logging removed. A registration of the application's
/// own keeps that logging unless the application removes it, and it writes the request's URL with its path, as the
/// documentation of UseForBellhopHttpJobs says.
/// </remarks>
public sealed class ChannelSecretTests
{
    private const string _canary = "cnry-hook-7c41e9b2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<NotificationChannelType> WebhookTypes =>
        [.. Enum.GetValues<NotificationChannelType>().Where(t => t != NotificationChannelType.Logger)];

    public static TheoryData<string> StartProblems => ["client-not-opted-in", "user-info", "too-long", "bad-scheme", "logger-with-url"];

    private static string SecretPath(string prefix) => $"/{prefix}/services/T000/B000/{_canary}?sig={_canary}";

    [Theory]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-407")]
    [MemberData(nameof(WebhookTypes))]
    public async Task TheWebhookUrl_IsInNoLogAtAnyLevel_NoStoredError_AndNoExceptionMessage_WhetherTheDeliveryIsSentRetriedFailedRefusedTimedOutOrUnreachable(
        NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target.Split('/')[1] switch
        {
            "sent" => e.RespondAsync(200),
            "timeout" => e.HoldAsync(),
            _ => e.RespondAsync(503, $"the body echoes {_canary}"),
        });
        using var closed = ClosedPort.Reserve();
        NotificationChannel[] channels =
        [
            ChannelHarness.Channel("sent", type, server.Url(SecretPath("sent"))),
            ChannelHarness.Channel("retried", type, server.Url(SecretPath("retried"))),
            ChannelHarness.Channel("refused", type, new Uri($"https://hooks.slack.com{SecretPath("refused")}")),
            ChannelHarness.Channel("timeout", type, server.Url(SecretPath("timeout"))),
            ChannelHarness.Channel("unreachable", type, new Uri($"http://127.0.0.1:{closed.Port}{SecretPath("unreachable")}")),
        ];
        await using var harness = await ChannelHarness.StartAsync(
            channels, [.. channels.Select(c => ChannelHarness.Rule($"r-{c.Name}", c.Name))], ["127.0.0.1"], maxAttempts: 2);

        var sent = await harness.AttemptAsync((await harness.RequestTestAsync("r-sent")).Id);
        var retried = await harness.AttemptAsync((await harness.RequestTestAsync("r-retried")).Id);
        harness.StoreClock.Now += TimeSpan.FromSeconds(10);
        var failed = await harness.AttemptAsync(retried.Id);
        var refused = await harness.AttemptAsync((await harness.RequestTestAsync("r-refused")).Id);
        var unreachable = await harness.AttemptAsync((await harness.RequestTestAsync("r-unreachable")).Id);
        var timeout = await TimeOutAsync(harness, server, (await harness.RequestTestAsync("r-timeout")).Id);

        (sent.State, retried.State, failed.State, refused.State, timeout.State, unreachable.State).Should().Be((
            NotificationDeliveryState.Sent, NotificationDeliveryState.Pending, NotificationDeliveryState.Failed,
            NotificationDeliveryState.Failed, NotificationDeliveryState.Pending, NotificationDeliveryState.Pending));
        (retried.LastError, failed.LastError).Should().Be(("The channel answered 503.", "The channel answered 503."));
        refused.LastError.Should().StartWith("The destination host hooks.slack.com is not on the destination allowlist");
        timeout.LastError.Should().Be("The channel did not answer within 10 s.");
        unreachable.LastError.Should().Be("The channel's host 127.0.0.1 could not be reached (ConnectionError).");
        harness.Deliveries().Select(d => d.LastError).Should().NotContain(e => e != null && e.Contains(_canary, StringComparison.Ordinal));
        harness.Node.Logged("NotificationDeliveryFailed").Select(e => e.Value("Host")).Should().BeEquivalentTo(["127.0.0.1", "hooks.slack.com"], "the host may be named");
        ExpectNoCanaryLogged(harness.Node);
        channels.Select(c => c.ToString()).Should().NotContain(text => text.Contains(_canary, StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "NFR-41")]
    [MemberData(nameof(WebhookTypes))]
    public void AChannelsToString_NamesItsHost_AndNoOtherPartOfItsUrl(NotificationChannelType type)
    {
        var channel = new NotificationChannel { Name = "ops", Type = type, Url = new Uri($"https://Hooks.Slack.com:8443{SecretPath("x")}#{_canary}"), ClientName = "hooks" };

        channel.ToString().Should().Be($"NotificationChannel {{ Name = ops, Type = {type}, Host = hooks.slack.com, ClientName = hooks }}");
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void TheLoggerChannelsToString_NamesItsNameAndType()
    {
        new NotificationChannel { Name = "log", Type = NotificationChannelType.Logger }.ToString().Should().Be("NotificationChannel { Name = log, Type = Logger }");
    }

    [Theory]
    [Trait("Req", "NFR-41")]
    [MemberData(nameof(StartProblems))]
    public async Task AConfiguredChannelThatFailsTheStart_IsNamed_ButItsUrlIsNot(string problem)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Bellhop:Notifications:Channels:ops:Type"] = problem == "logger-with-url" ? "Logger" : "Slack",
            ["Bellhop:Notifications:Channels:ops:Url"] = problem switch
            {
                "user-info" => $"https://bellhop:{_canary}@hooks.slack.com{SecretPath("x")}",
                "too-long" => $"https://hooks.slack.com{SecretPath("x")}&pad={new string('a', NotificationChannel.MaxUrlLength)}",
                "bad-scheme" => $"ftp://hooks.slack.com{SecretPath("x")}",
                _ => $"https://hooks.slack.com{SecretPath("x")}",
            },
        };
        if (problem == "client-not-opted-in")
        {
            settings["Bellhop:Notifications:Channels:ops:ClientName"] = "not-opted-in";
        }

        var node = JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)), client: false, configure: b => b.AddAlerts(), configuration: settings);
        await using (node)
        {
            var failure = (await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()).Which;

            failure.Message.Should().Contain("The notification channel \"ops\" in configuration section Bellhop:Notifications:Channels");
            failure.ToString().Should().NotContain(_canary).And.NotContain("/services/");
            ExpectNoCanaryLogged(node);
        }
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void AChannelInCodeThatIsNotValid_IsRefused_WithAMessageThatDoesNotQuoteItsUrl()
    {
        var channel = new NotificationChannel
        {
            Name = "ops",
            Type = NotificationChannelType.Webhook,
            Url = new Uri($"https://hooks.example.com{SecretPath("x")}&pad={new string('a', NotificationChannel.MaxUrlLength)}"),
        };
        var services = HostingTesting.Builder().Services;

        var refused = FluentActions.Invoking(() => services.AddBellhop(b => b.AddAlerts(a => a.AddChannel(channel)))).Should().Throw<ArgumentException>().Which;

        refused.Message.Should().StartWith("The notification channel \"ops\" has a Url of ");
        refused.ToString().Should().NotContain(_canary);
    }

    [Theory]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "TECH-113")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARegistrationOfTheApplicationsOwn_HasTheFactorysLoggingOfThePathRemovedByTheOptIn_UnlessALoggerIsAddedBack_WhileBellhopsOwnEventsNeverNameIt(bool addLoggerBack)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", NotificationChannelType.Slack, server.Url(SecretPath("app")), "app-hooks")],
            [ChannelHarness.Rule("alerts", "hook")],
            ["127.0.0.1"],
            configure: b =>
            {
                var registration = b.Services.AddHttpClient("app-hooks").AddDefaultLogger().UseForBellhopHttpJobs();
                if (addLoggerBack)
                {
                    registration.AddDefaultLogger();
                }
            });

        (await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id)).State.Should().Be(NotificationDeliveryState.Sent);

        var factoryLogs = harness.Node.Logs.Entries.Where(e => e.Category.StartsWith("System.Net.Http.HttpClient.app-hooks.", StringComparison.Ordinal)).ToList();
        if (addLoggerBack)
        {
            factoryLogs.Should().Contain(e => e.Message.Contains($"/services/T000/B000/{_canary}", StringComparison.Ordinal), "a logger added after the opt-in is the application's choice");
        }
        else
        {
            factoryLogs.Should().BeEmpty("the opt-in removes the factory's logging, the logger added before it included");
        }

        ExpectNoCanaryLogged(harness.Node, e => !e.Category.StartsWith("System.Net.Http.HttpClient.", StringComparison.Ordinal));
    }

    /// <summary>Claims the delivery's attempt, waits for its request to arrive and hang, then lets the 10 s timeout pass.</summary>
    private static async Task<NotificationDelivery> TimeOutAsync(ChannelHarness harness, LocalHttpServer server, long id)
    {
        var mark = harness.Outcomes(id).Count;
        await harness.ClaimAsync(id);
        await Eventually.Async(() => server.Requests.Any(r => r.Target.StartsWith("/timeout/", StringComparison.Ordinal)), "the held request arrived");
        harness.Node.Clock.Advance(TimeSpan.FromSeconds(10));
        await harness.OutcomeAsync(id, mark);
        return harness.Delivery(id);
    }

    private static void ExpectNoCanaryLogged(JobNode node, Func<LogEntry, bool>? which = null)
    {
        var entries = node.Logs.Entries.Where(which ?? (_ => true)).ToList();
        entries.Should().NotBeEmpty();
        foreach (var entry in entries)
        {
            var texts = new List<string?> { entry.Message, entry.Exception?.ToString() };
            texts.AddRange(entry.State?.Values.Select(v => v?.ToString()) ?? []);
            texts.Should().NotContain(t => t != null && t.Contains(_canary, StringComparison.Ordinal), "entry {0} ({1}) must not carry the webhook URL", entry.EventId, entry.Category);
        }
    }
}
