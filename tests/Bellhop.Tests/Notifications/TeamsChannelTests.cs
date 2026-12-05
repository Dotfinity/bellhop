using System.Text.Json;
using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The Microsoft Teams preset, end to end through a running alerts node against a local stub: one POST of a Workflows
/// webhook message holding an Adaptive Card 1.4 whose only text is a TextRun, and the stub's 2xx marks the delivery Sent.
/// </summary>
public sealed class TeamsChannelTests
{
    private const char _zwsp = '\u200B';

    [Fact]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-409")]
    public async Task ATestDelivery_IsPostedOnce_AsAnAdaptiveCardInAMessage_AndTheStubs202MarksItSentOnTheFirstAttempt()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(202));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("teams", NotificationChannelType.Teams, server.Url("/workflows/abc/triggers/manual/paths/invoke?sig=xyz"))],
            [ChannelHarness.Rule("deploys", "teams")],
            ["127.0.0.1"]);
        var test = await harness.RequestTestAsync("deploys");

        var delivery = await harness.AttemptAsync(test.Id);

        (delivery.State, delivery.Attempts, delivery.LastError).Should().Be((NotificationDeliveryState.Sent, 1, (string?)null));
        var request = server.Requests.Should().ContainSingle().Subject;
        (request.Method, request.Target, request.Headers["Content-Type"])
            .Should().Be(("POST", "/workflows/abc/triggers/manual/paths/invoke?sig=xyz", "application/json; charset=utf-8"));
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        root.GetProperty("type").GetString().Should().Be("message");
        var attachment = root.GetProperty("attachments").EnumerateArray().Should().ContainSingle().Subject;
        attachment.GetProperty("contentType").GetString().Should().Be("application/vnd.microsoft.card.adaptive");
        var card = attachment.GetProperty("content");
        (card.GetProperty("$schema").GetString(), card.GetProperty("type").GetString(), card.GetProperty("version").GetString())
            .Should().Be(("http://adaptivecards.io/schemas/adaptive-card.json", "AdaptiveCard", "1.4"));
        var block = card.GetProperty("body").EnumerateArray().Should().ContainSingle().Subject;
        block.GetProperty("type").GetString().Should().Be("RichTextBlock");
        var run = block.GetProperty("inlines").EnumerateArray().Should().ContainSingle().Subject;
        run.EnumerateObject().Select(p => p.Name).Should().Equal("type", "text");
        (run.GetProperty("type").GetString(), run.GetProperty("text").GetString())
            .Should().Be(("TextRun", "Bellhop test alert for notification rule deploys (deadLettered), sent with 'send test' on the dashboard."));
    }

    [Fact]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "REQ-407")]
    public async Task AHostileSubject_ReachesTeamsAsInertText_InTheOneTextRun()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("teams", NotificationChannelType.Teams, server.Url("/invoke"))],
            [ChannelHarness.Rule("deploys", "teams", "**{rule}** fired for {subject}")],
            ["127.0.0.1"]);
        var created = await harness.CreateAsync("deploys", "[x](https://evil.example) @here a@b.example");

        var delivery = await harness.AttemptAsync(created.Id);

        delivery.State.Should().Be(NotificationDeliveryState.Sent);
        using var body = JsonDocument.Parse(server.Requests.Should().ContainSingle().Subject.Body);
        var runs = body.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body")[0].GetProperty("inlines");
        runs.GetArrayLength().Should().Be(1);
        runs[0].GetProperty("text").GetString().Should()
            .Be($"**deploys** fired for [x](https:{_zwsp}//evil.{_zwsp}example) @{_zwsp}here a@{_zwsp}b.{_zwsp}example");
    }
}
