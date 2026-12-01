using System.Text.Json;
using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The generic JSON webhook channel, end to end through a running alerts node against a local stub: one POST of the
/// fixed JSON envelope, with the message rendered from the rule's template, and the stub's 2xx marks the delivery Sent.
/// </summary>
public sealed class WebhookChannelTests
{
    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "TECH-113")]
    public async Task ADelivery_IsPostedOnce_AsTheJsonEnvelope_WithTheTemplatesMessage_AndTheStubs2xxMarksItSentOnTheFirstAttempt()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(204));
        var rule = NotificationStoreChecks.Rule("backlog", NotificationTrigger.QueueDepth) with
        {
            Channel = "hook",
            Template = "Queue {subject} is over its depth: rule {rule} ({trigger}), delivery {deliveryId} at {createdAt}.",
        };
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", NotificationChannelType.Webhook, server.Url("/hooks/bellhop?team=ops"))], [rule], ["127.0.0.1"]);
        var created = await harness.CreateAsync("backlog", "emails");

        var delivery = await harness.AttemptAsync(created.Id);

        (delivery.State, delivery.Attempts, delivery.LastError).Should().Be((NotificationDeliveryState.Sent, 1, (string?)null));
        var request = server.Requests.Should().ContainSingle().Subject;
        (request.Method, request.Target, request.Headers["Content-Type"]).Should().Be(("POST", "/hooks/bellhop?team=ops", "application/json; charset=utf-8"));
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("deliveryId", "rule", "trigger", "subject", "isTest", "isDigest", "createdAt", "attempt", "message");
        (root.GetProperty("deliveryId").GetInt64(), root.GetProperty("rule").GetString(), root.GetProperty("trigger").GetString(), root.GetProperty("subject").GetString())
            .Should().Be((created.Id, "backlog", "queueDepth", "emails"));
        (root.GetProperty("isTest").GetBoolean(), root.GetProperty("isDigest").GetBoolean(), root.GetProperty("createdAt").GetString(), root.GetProperty("attempt").GetInt32())
            .Should().Be((false, false, "2026-11-10T09:00:00Z", 1));
        root.GetProperty("message").GetString().Should()
            .Be($"Queue emails is over its depth: rule backlog (queueDepth), delivery {created.Id} at 2026-11-10T09:00:00Z.");
        harness.Node.Logged("NotificationDeliverySent").Should().ContainSingle().Which.Value("Attempt").Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-409")]
    public async Task ATestDelivery_IsPostedWithIsTestTrue_TheTestSubject_AndTheDefaultTestMessage()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, "ok"));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", NotificationChannelType.Webhook, server.Url("/hook"))], [ChannelHarness.Rule("dead-letters", "hook")], ["127.0.0.1"]);
        var test = await harness.RequestTestAsync("dead-letters");

        var delivery = await harness.AttemptAsync(test.Id);

        (delivery.State, delivery.Attempts, delivery.IsTest).Should().Be((NotificationDeliveryState.Sent, 1, true));
        using var body = JsonDocument.Parse(server.Requests.Should().ContainSingle().Subject.Body);
        (body.RootElement.GetProperty("isTest").GetBoolean(), body.RootElement.GetProperty("subject").GetString()).Should().Be((true, NotificationDelivery.TestSubject));
        body.RootElement.GetProperty("message").GetString().Should()
            .Be("Bellhop test alert for notification rule dead-letters (deadLettered), sent with 'send test' on the dashboard.");
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "REQ-407")]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(202)]
    [InlineData(299)]
    public async Task Any2xx_IsAccepted(int status)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(status));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", NotificationChannelType.Webhook, server.Url("/hook"))], [ChannelHarness.Rule("dead-letters", "hook")], ["127.0.0.1"]);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("dead-letters")).Id);

        (delivery.State, delivery.Attempts).Should().Be((NotificationDeliveryState.Sent, 1));
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "REQ-408")]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task AStatusOutside2xx_IsARejection_SoTheDeliveryStaysPending_WithTheStatusAsItsError(int status)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(status, "the body is never kept"));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("hook", NotificationChannelType.Webhook, server.Url("/hook"))], [ChannelHarness.Rule("dead-letters", "hook")], ["127.0.0.1"]);

        var delivery = await harness.AttemptAsync((await harness.RequestTestAsync("dead-letters")).Id);

        (delivery.State, delivery.Attempts, delivery.LastError).Should().Be((NotificationDeliveryState.Pending, 1, $"The channel answered {status}."));
        server.Requests.Should().ContainSingle();
    }
}
