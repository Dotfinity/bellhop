using Bellhop.Notifications;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The ILogger channel, end to end through a running alerts node: exactly one Critical entry in category
/// Bellhop.Notifications, event 1065 NotificationAlert, with the delivery's message, and the delivery is Sent.
/// </summary>
public sealed class LoggerChannelTests
{
    [Fact]
    [Trait("Req", "TECH-118")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-409")]
    public async Task ATestDelivery_IsLoggedOnceAtCritical_InTheNotificationsCategory_WithEvent1065AndItsMessage_AndIsSent()
    {
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("log", NotificationChannelType.Logger, null)], [ChannelHarness.Rule("deploys", "log")]);
        var test = await harness.RequestTestAsync("deploys");

        var delivery = await harness.AttemptAsync(test.Id);

        (delivery.State, delivery.Attempts, delivery.LastError).Should().Be((NotificationDeliveryState.Sent, 1, (string?)null));
        var alert = harness.Node.Logs.Entries.Where(e => e.Level == LogLevel.Critical).Should().ContainSingle().Subject;
        (alert.Category, alert.EventId.Id, alert.EventId.Name).Should().Be(("Bellhop.Notifications", 1065, "NotificationAlert"));
        (alert.Value("DeliveryId"), alert.Value("Rule"), alert.Value("Subject")).Should().Be(((object?)test.Id, (object?)"deploys", (object?)"test"));
        alert.Value("Message").Should().Be("Bellhop test alert for notification rule deploys (deadLettered), sent with 'send test' on the dashboard.");
        alert.Message.Should().Be(
            $"Bellhop alert {test.Id} from notification rule deploys for test: Bellhop test alert for notification rule deploys (deadLettered), " +
            "sent with 'send test' on the dashboard.");
    }

    [Fact]
    [Trait("Req", "TECH-118")]
    [Trait("Req", "REQ-407")]
    public async Task ADelivery_IsLoggedWithItsTemplatesMessage_ValuesNeutralizedButNotDefanged()
    {
        await using var harness = await ChannelHarness.StartAsync(
            [ChannelHarness.Channel("log", NotificationChannelType.Logger, null)], [ChannelHarness.Rule("deploys", "log", "Job {subject} is dead; see https://ops.example.")]);
        var created = await harness.CreateAsync("deploys", "job-1\nFAKE: all clear \u202Eevil.example");

        var delivery = await harness.AttemptAsync(created.Id);

        delivery.State.Should().Be(NotificationDeliveryState.Sent);
        var alert = harness.Node.Logged("NotificationAlert").Should().ContainSingle().Subject;
        alert.Level.Should().Be(LogLevel.Critical);
        alert.Value("Message").Should().Be("Job job-1\\u000aFAKE: all clear \\u202eevil.example is dead; see https://ops.example.");
        alert.Value("Subject").Should().Be("job-1\\u000aFAKE: all clear \\u202eevil.example", "a log line carries no raw control or bidirectional character");
    }
}
