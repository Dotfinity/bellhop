using System.Globalization;
using Bellhop.Http;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Every webhook channel (the generic webhook, Slack and Teams) obeys the outbound rules of HTTP jobs: only hosts on the
/// destination allowlist, empty by default; the private-address rule for a host only a wildcard covers, before the
/// request and when its connection is made; redirects only to the same scheme, host and port, at most MaxRedirects; a
/// registration's own hosts; and no credentials in the URL. A refused destination is Failed at once, as retrying it
/// cannot succeed: the attempt is counted, an error is logged naming the rule and the channel, and the metric counts it.
/// </summary>
public sealed class ChannelOutboundRulesTests
{
    private const string _public = "93.184.216.34";
    private const string _host = "hooks.bellhop.test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<NotificationChannelType> WebhookTypes =>
        [.. Enum.GetValues<NotificationChannelType>().Where(t => t != NotificationChannelType.Logger)];

    public static TheoryData<NotificationChannelType, string> TypesAndExactHosts => Cross(["127.0.0.1", "localhost"]);

    public static TheoryData<NotificationChannelType, string> TypesAndFollowedRedirects => Cross(["307", "308"]);

    public static TheoryData<NotificationChannelType, string> TypesAndBodyDroppingRedirects => Cross(["301", "302", "303"]);

    public static TheoryData<NotificationChannelType, string> TypesAndUnfollowedRedirects => Cross(["other-host", "other-port", "other-scheme", "user-info"]);

    [Theory]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(WebhookTypes))]
    public async Task WithTheDefaultEmptyAllowlist_NothingIsSent_AndTheDeliveryIsFailedAtOnce_CountedLoggedAndMeasured(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await StartAsync(type, server.Url("/hook"), allowlist: null);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        await ExpectRefusedAsync(harness, delivery, type, "127.0.0.1", "is not on the destination allowlist");
        server.Connections.Should().Be(0, "nothing was sent to a host the allowlist does not permit");
    }

    [Theory]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(WebhookTypes))]
    public async Task AHostOffTheAllowlist_IsRefused_AndTheDeliveryIsFailedAtOnce(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await StartAsync(type, server.Url("/hook"), ["hooks.slack.com", "*.webhook.office.com"]);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        await ExpectRefusedAsync(harness, delivery, type, "127.0.0.1", "is not on the destination allowlist");
        (server.Connections, harness.Resolver.Asked.Count).Should().Be((0, 0), "a host off the allowlist is refused without resolving it");
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(WebhookTypes))]
    public async Task AHostOnlyAWildcardCovers_ThatResolvesToLoopback_IsRefusedBeforeTheRequest(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await StartAsync(type, At(server, "/hook"), ["*.bellhop.test"]);
        harness.Resolver.Answer(_host, "127.0.0.1");

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        await ExpectRefusedAsync(harness, delivery, type, _host, "resolves to a private-network or loopback address");
        (server.Connections, harness.Resolver.CallsFor(_host)).Should().Be((0, 1));
    }

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(WebhookTypes))]
    public async Task AHostOnlyAWildcardCovers_ThatTurnsPrivateOnlyWhenTheConnectionIsMade_IsRefused_WithoutAConnection(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await StartAsync(type, At(server, "/hook"), ["*.bellhop.test"]);
        harness.Resolver.AnswerInTurn(_host, [_public], ["127.0.0.1"]);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        await ExpectRefusedAsync(harness, delivery, type, _host, "resolves to a private-network or loopback address");
        (server.Connections, harness.Resolver.CallsFor(_host)).Should().Be((0, 2), "once before the request, once when its connection was made");
    }

    [Theory]
    [Trait("Req", "INV-401")]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-407")]
    [MemberData(nameof(TypesAndExactHosts))]
    public async Task ALoopbackHostThatIsItselfAnAllowlistEntry_IsSentTo(NotificationChannelType type, string host)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await StartAsync(type, server.Url("/hook", host), [host]);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Sent, 1));
        server.Requests.Should().ContainSingle().Which.Target.Should().Be("/hook");
        harness.Resolver.Asked.Should().BeEmpty("an exact entry is permitted without resolving it");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-408")]
    [MemberData(nameof(WebhookTypes))]
    public async Task WithMaxRedirectsZero_ASameOriginRedirect_IsNotFollowed_AndIsARejection_SoTheDeliveryIsRetried(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target == "/hook" ? e.RedirectAsync(302, "/next") : e.RespondAsync(200));
        await using var harness = await StartAsync(type, server.Url("/hook"), ["127.0.0.1"]);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Pending, 1));
        delivery.LastError.Should().StartWith("The channel answered 302, a redirect Bellhop did not follow");
        delivery.NextAttemptAt.Should().Be(harness.StoreClock.Now + TimeSpan.FromSeconds(10), "a rejection is retried after the backoff");
        server.Requests.Select(r => r.Target).Should().Equal("/hook");
        harness.Node.Logged("NotificationDeliveryFailed").Should().BeEmpty();
        harness.FailedCount("alerts", "hook").Should().Be(0);
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-407")]
    [MemberData(nameof(TypesAndFollowedRedirects))]
    public async Task WithMaxRedirectsTwo_SameOriginRedirectsThatKeepTheMethod_AreFollowed_WithTheSameBody_AndThe2xxIsAccepted(NotificationChannelType type, string status)
    {
        var code = int.Parse(status, CultureInfo.InvariantCulture);
        await using var server = LocalHttpServer.Start(e => e.Request.Target switch
        {
            "/hook" => e.RedirectAsync(code, "/moved"),
            "/moved" => e.RedirectAsync(code, "/final?x=1"),
            _ => e.RespondAsync(200),
        });
        await using var harness = await StartAsync(type, server.Url("/hook"), ["127.0.0.1"], maxRedirects: 2);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Sent, 1));
        var requests = server.Requests.ToList();
        requests.Select(r => (r.Method, r.Target)).Should().Equal(("POST", "/hook"), ("POST", "/moved"), ("POST", "/final?x=1"));
        requests.Select(r => r.Body).Distinct().Should().ContainSingle("every hop carried the same message");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-408")]
    [MemberData(nameof(WebhookTypes))]
    public async Task ARedirectPastMaxRedirects_IsNotFollowed_AndIsARejection(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target switch
        {
            "/hook" => e.RedirectAsync(307, "/moved"),
            "/moved" => e.RedirectAsync(307, "/final"),
            _ => e.RespondAsync(200),
        });
        await using var harness = await StartAsync(type, server.Url("/hook"), ["127.0.0.1"], maxRedirects: 1);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Pending, 1));
        delivery.LastError.Should().StartWith("The channel answered 307, a redirect Bellhop did not follow");
        server.Requests.Select(r => r.Target).Should().Equal("/hook", "/moved");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-408")]
    [MemberData(nameof(TypesAndBodyDroppingRedirects))]
    public async Task ASameOriginRedirectThatWouldTurnThePostIntoAGet_IsNotFollowed_SoTheMessageIsNeverDropped_AndItIsARejection(NotificationChannelType type, string status)
    {
        var code = int.Parse(status, CultureInfo.InvariantCulture);
        await using var server = LocalHttpServer.Start(e => e.Request.Target == "/hook" ? e.RedirectAsync(code, "/next") : e.RespondAsync(200));
        await using var harness = await StartAsync(type, server.Url("/hook"), ["127.0.0.1"], maxRedirects: 5);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Pending, 1), "a GET without the message is no delivery");
        delivery.LastError.Should().StartWith($"The channel answered {code}, a redirect Bellhop did not follow");
        server.Requests.Select(r => r.Target).Should().Equal("/hook");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "INV-404")]
    [Trait("Req", "REQ-408")]
    [MemberData(nameof(TypesAndUnfollowedRedirects))]
    public async Task ARedirectToAnotherHostPortOrScheme_OrWithUserInformation_IsNeverFollowed_WhateverMaxRedirectsAllows(NotificationChannelType type, string target)
    {
        await using var other = LocalHttpServer.Start(e => e.RespondAsync(200));
        var location = "";
        await using var server = LocalHttpServer.Start(e => e.Request.Target == "/hook" ? e.RedirectAsync(307, location) : e.RespondAsync(200));
        location = target switch
        {
            "other-host" => server.Url("/next", "localhost").ToString(),
            "other-port" => other.Url("/next").ToString(),
            "other-scheme" => server.Url("/next", scheme: "https").ToString(),
            _ => $"http://user:pw@127.0.0.1:{server.Port}/next",
        };
        await using var harness = await StartAsync(type, server.Url("/hook"), ["127.0.0.1", "localhost"], maxRedirects: 5);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Pending, 1));
        delivery.LastError.Should().StartWith("The channel answered 307, a redirect Bellhop did not follow");
        server.Requests.Select(r => r.Target).Should().Equal("/hook");
        other.Connections.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "INV-401")]
    [Trait("Req", "TECH-113")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(WebhookTypes))]
    public async Task ARegistrationLimitedToOtherHosts_RefusesTheChannelsHost_EvenThoughTheAllowlistPermitsIt(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await StartAsync(
            type,
            server.Url("/hook"),
            ["127.0.0.1", "hooks.slack.com"],
            clientName: "slack-only",
            configure: b => b.Services.AddHttpClient("slack-only").UseForBellhopHttpJobs("hooks.slack.com"));

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("alerts")).Id);

        await ExpectRefusedAsync(harness, delivery, type, "127.0.0.1", "is not one of the hosts the HttpClient registration \"slack-only\" was opted in for");
        server.Connections.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(WebhookTypes))]
    public void AChannelDefinedInCode_WithUserInformationInItsUrl_IsRefused_WithoutQuotingIt(NotificationChannelType type)
    {
        var builder = HostingTesting.Builder();

        var refused = FluentActions.Invoking(() => builder.Services.AddBellhop(b => b.AddAlerts(a =>
                a.AddChannel(ChannelHarness.Channel("hook", type, new Uri("https://bellhop:s3cr3t-pw@hooks.example.com/hook"))))))
            .Should().Throw<ArgumentException>().Which;

        refused.Message.Should().Contain("The notification channel \"hook\" has a Url with user information. Credentials go on the named HttpClient registration");
        refused.Message.Should().NotContain("s3cr3t-pw").And.NotContain("bellhop:").And.NotContain("hooks.example.com/hook");
    }

    [Theory]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(WebhookTypes))]
    public async Task AConfiguredChannel_WithUserInformationInItsUrl_FailsTheStart_WithoutQuotingIt_AndNothingIsSent(NotificationChannelType type)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var store = new Bellhop.Storage.InMemoryJobStore(new ManualClock(JobNode.Start));
        var node = JobNode.Create(store, client: false, configure: b => b.AddAlerts(a => a.AddRule(ChannelHarness.Rule("alerts", "hook"))), configuration: new Dictionary<string, string?>
        {
            ["Bellhop:DestinationAllowlist:0"] = "127.0.0.1",
            ["Bellhop:Notifications:Channels:hook:Type"] = type.ToString(),
            ["Bellhop:Notifications:Channels:hook:Url"] = $"http://bellhop:s3cr3t-pw@127.0.0.1:{server.Port}/hook",
        });
        await using (node)
        {
            var failure = (await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()).Which;

            failure.Message.Should().Contain(
                "The notification channel \"hook\" in configuration section Bellhop:Notifications:Channels has a Url with user information.");
            failure.ToString().Should().NotContain("s3cr3t-pw").And.NotContain("bellhop:");
            (node.Store.SchemaReads, server.Connections).Should().Be((0, 0));
        }
    }

    private static TheoryData<NotificationChannelType, string> Cross(IReadOnlyList<string> values)
    {
        var data = new TheoryData<NotificationChannelType, string>();
        foreach (var type in Enum.GetValues<NotificationChannelType>().Where(t => t != NotificationChannelType.Logger))
        {
            foreach (var value in values)
            {
                data.Add(type, value);
            }
        }

        return data;
    }

    private static Uri At(LocalHttpServer server, string path) => new($"http://{_host}:{server.Port}{path}");

    private static Task<ChannelHarness> StartAsync(
        NotificationChannelType type,
        Uri url,
        IReadOnlyList<string>? allowlist,
        int? maxRedirects = null,
        string? clientName = null,
        Action<BellhopBuilder>? configure = null) =>
        ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", type, url, clientName)], [ChannelHarness.Rule("alerts", "hook")], allowlist, maxRedirects, configure: configure);

    private static async Task ExpectRefusedAsync(ChannelHarness harness, NotificationDelivery delivery, NotificationChannelType type, string host, string reason)
    {
        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Failed, 1), "a refused destination is failed at once, its attempt counted");
        delivery.LastError.Should().Contain($"The destination host {host} ").And.Contain(reason);
        var error = harness.Node.Logged("NotificationDeliveryFailed").Should().ContainSingle().Subject;
        (error.Level, error.EventId.Id).Should().Be((LogLevel.Error, 1068));
        (error.Value("Rule"), error.Value("Channel"), error.Value("ChannelType"), error.Value("Host"), error.Value("Attempts"))
            .Should().Be(((object?)"alerts", (object?)"hook", (object?)type.ToString(), (object?)host, (object?)1));
        // The sender counts the failure just after it logs it, and the attempt's wait ends at the log.
        await Eventually.Async(() => harness.FailedCount("alerts", "hook") > 0, "the failed delivery was counted");
        harness.FailedCount("alerts", "hook").Should().Be(1);
        harness.Node.Logged("NotificationDeliveryRetrying").Should().BeEmpty();
    }
}
