using System.Text.Json;
using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The Slack incoming-webhook preset, end to end through a running alerts node against a local stub: one POST of
/// Slack's message format with every formatting, mention and unfurl off, and the stub's 2xx marks the delivery Sent.
/// </summary>
public sealed class SlackChannelTests
{
    private const char _zwsp = '\u200B';

    [Fact]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-409")]
    public async Task ATestDelivery_IsPostedOnce_InSlacksIncomingWebhookFormat_AndTheStubsOkMarksItSentOnTheFirstAttempt()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, "ok"));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("slack", NotificationChannelType.Slack, server.Url("/services/T000/B000/XXXX"))],
            [ChannelHarness.Rule("deploys", "slack")],
            ["127.0.0.1"]);
        var test = await harness.RequestTestAsync("deploys");

        var delivery = await harness.AttemptAsync(test.Id);

        (delivery.State, delivery.Attempts, delivery.LastError).Should().Be((NotificationDeliveryState.Sent, 1, (string?)null));
        var request = server.Requests.Should().ContainSingle().Subject;
        (request.Method, request.Target, request.Headers["Content-Type"]).Should().Be(("POST", "/services/T000/B000/XXXX", "application/json; charset=utf-8"));
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("text", "mrkdwn", "parse", "link_names", "unfurl_links", "unfurl_media");
        root.GetProperty("text").GetString().Should()
            .Be("Bellhop test alert for notification rule deploys (deadLettered), sent with 'send test' on the dashboard.");
        (root.GetProperty("mrkdwn").GetBoolean(), root.GetProperty("parse").GetString(), root.GetProperty("link_names").GetBoolean())
            .Should().Be((false, "none", false));
        (root.GetProperty("unfurl_links").GetBoolean(), root.GetProperty("unfurl_media").GetBoolean()).Should().Be((false, false));
    }

    [Fact]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "REQ-407")]
    public async Task AHostileRuleNameAndSubject_ReachSlackAsInertText_WhileTheTemplatesOwnLinkIsKept()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, "ok"));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("slack", NotificationChannelType.Slack, server.Url("/services/T000/B000/XXXX"))],
            [ChannelHarness.Rule("<!channel>", "slack", "{rule} fired for {subject}; runbook https://ops.example/runbook")],
            ["127.0.0.1"]);
        var created = await harness.CreateAsync("<!channel>", "<@U123> @here <https://evil.example|click>");

        var delivery = await harness.AttemptAsync(created.Id);

        delivery.State.Should().Be(NotificationDeliveryState.Sent);
        using var body = JsonDocument.Parse(server.Requests.Should().ContainSingle().Subject.Body);
        body.RootElement.GetProperty("text").GetString().Should().Be(
            $"&lt;!channel&gt; fired for &lt;@{_zwsp}U123&gt; @{_zwsp}here &lt;https:{_zwsp}//evil.{_zwsp}example|click&gt;; runbook https://ops.example/runbook");
    }
}
