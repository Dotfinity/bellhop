using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's notifications: which node holds the notification lease, the rules the lease holder last published to
/// the store and the latest deliveries, read as <see cref="DashboardStoreReads"/> says, and the send test action. The
/// rules are the holder's, not this node's, so a node that only serves the dashboard lists what the alerts node evaluates.
/// </summary>
/// <param name="reads">How the reads use the store.</param>
/// <param name="actions">Runs the send test action.</param>
/// <param name="node">This node's id, recorded on the test deliveries its dashboard requests.</param>
internal sealed class DashboardNotifications(DashboardStoreReads reads, DashboardActions actions, string node)
{
    /// <summary>The most deliveries each list of <c>GET {path}/api/notifications</c> holds, newest first.</summary>
    public const int MaxListedDeliveries = 50;

    /// <summary>The 404 detail of a test for a rule nobody published; it does not echo the name sent.</summary>
    public const string UnknownRule = "No published notification rule has this name, so no test was requested.";

    private static readonly ImmutableArray<string> _ruleOnly = ["rule"];

    /// <summary><c>GET {path}/api/notifications</c>.</summary>
    public Task WriteAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var lease = await reads.ReadAsync(store.GetNotificationLeaseAsync, ct).ConfigureAwait(false);
            var published = await reads.ReadAsync(store.GetNotificationRulesAsync, ct).ConfigureAwait(false);
            var deliveries = await reads.ReadAsync(
                ct => store.GetLatestNotificationDeliveriesAsync(null, MaxListedDeliveries, ct), ct).ConfigureAwait(false);
            var failed = await reads.ReadAsync(
                ct => store.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Failed, MaxListedDeliveries, ct), ct).ConfigureAwait(false);
            await reads.RespondAsync(context, writer => Write(writer, lease, published, deliveries, failed)).ConfigureAwait(false);
        });

    /// <summary>
    /// <c>POST {path}/api/notifications/test</c>: a pending test delivery for the published rule, created or, while one
    /// is pending, that one. Only the lease holder sends it, so the answer is 202. It needs only the store, so a node
    /// without the client, the worker or the alerts registration can request one.
    /// </summary>
    public Task TestAsync(HttpContext context) =>
        actions.RunAsync(context, "send notification test", _ruleOnly, values =>
            FindRuleProblem(values, out var rule) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction($"notification rule {DashboardActions.Quote(rule)}", async (store, ct) =>
                {
                    var delivery = await store.RequestNotificationTestAsync(rule, node, ct).ConfigureAwait(false)
                        ?? throw new DashboardActionRefusedException(StatusCodes.Status404NotFound, "UnknownRule", UnknownRule);
                    return new DashboardActionResult(
                        string.Create(CultureInfo.InvariantCulture, $"test delivery {delivery.Id} is {StateText(delivery.State)}"),
                        writer =>
                        {
                            writer.WriteStartObject();
                            writer.WritePropertyName("delivery");
                            WriteDelivery(writer, delivery);
                            writer.WriteEndObject();
                        },
                        StatusCodes.Status202Accepted);
                }));

    /// <summary>What an origin or trigger this release has no name for is written as.</summary>
    public const string Unknown = "unknown";

    /// <summary>
    /// A rule's trigger in the JSON API: the member's name in camel case, or <see cref="Unknown"/> for one a newer node
    /// published, so one rule this release cannot name does not hide the others.
    /// </summary>
    public static string TriggerText(NotificationTrigger trigger) => trigger switch
    {
        NotificationTrigger.DeadLettered => "deadLettered",
        NotificationTrigger.RepeatedFailures => "repeatedFailures",
        NotificationTrigger.FailureRate => "failureRate",
        NotificationTrigger.RecurringLate => "recurringLate",
        NotificationTrigger.NodeLost => "nodeLost",
        NotificationTrigger.QueueDepth => "queueDepth",
        NotificationTrigger.ThrottleStarved => "throttleStarved",
        _ => Unknown,
    };

    /// <summary>Where a rule was defined, in the JSON API; <see cref="Unknown"/> for an origin a newer node published.</summary>
    public static string OriginText(NotificationRuleOrigin origin) => origin switch
    {
        NotificationRuleOrigin.Code => "code",
        NotificationRuleOrigin.Configuration => "configuration",
        _ => Unknown,
    };

    /// <summary>A delivery's state in the JSON API; <see cref="Unknown"/> for a state a newer node wrote.</summary>
    public static string StateText(NotificationDeliveryState state) => state switch
    {
        NotificationDeliveryState.Pending => "pending",
        NotificationDeliveryState.Sent => "sent",
        NotificationDeliveryState.Suppressed => "suppressed",
        NotificationDeliveryState.Failed => "failed",
        _ => Unknown,
    };

    /// <summary>A rule's duration as configuration takes it: [d.]hh:mm:ss[.fffffff].</summary>
    public static string DurationText(TimeSpan duration) => duration.ToString("c", CultureInfo.InvariantCulture);

    // The lease's token is the fencing credential of every write made under it, so only its holder and expiry are written.
    private static void Write(
        Utf8JsonWriter writer,
        NotificationLease? lease,
        NotificationRuleSet? published,
        IReadOnlyList<NotificationDelivery> deliveries,
        IReadOnlyList<NotificationDelivery> failed)
    {
        writer.WriteStartObject();
        if (lease is null)
        {
            writer.WriteNull("lease");
        }
        else
        {
            writer.WriteStartObject("lease");
            writer.WriteString("node", lease.Node);
            writer.WriteString("expiresAt", lease.ExpiresAt.ToUniversalTime());
            writer.WriteEndObject();
        }

        if (published is null)
        {
            writer.WriteNull("published");
        }
        else
        {
            writer.WriteStartObject("published");
            writer.WriteString("node", published.Node);
            writer.WriteString("at", published.PublishedAt.ToUniversalTime());
            writer.WriteStartArray("rules");
            foreach (var rule in published.Rules)
            {
                WriteRule(writer, rule);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        WriteDeliveries(writer, "deliveries", deliveries);
        WriteDeliveries(writer, "failed", failed);
        writer.WriteEndObject();
    }

    private static void WriteDeliveries(Utf8JsonWriter writer, string name, IReadOnlyList<NotificationDelivery> deliveries)
    {
        writer.WriteStartArray(name);
        foreach (var delivery in deliveries)
        {
            WriteDelivery(writer, delivery);
        }

        writer.WriteEndArray();
    }

    // A final delivery keeps the due time it had when last written, which no longer means anything, so it is written as null.
    private static void WriteDelivery(Utf8JsonWriter writer, NotificationDelivery delivery)
    {
        writer.WriteStartObject();
        writer.WriteNumber("id", delivery.Id);
        writer.WriteString("rule", delivery.Rule);
        writer.WriteString("subject", delivery.Subject);
        writer.WriteString("state", StateText(delivery.State));
        writer.WriteBoolean("isTest", delivery.IsTest);
        writer.WriteBoolean("isDigest", delivery.IsDigest);
        writer.WriteNumber("attempts", delivery.Attempts);
        writer.WriteString("createdAt", delivery.CreatedAt.ToUniversalTime());
        writer.WriteString("updatedAt", delivery.UpdatedAt.ToUniversalTime());
        if (delivery.State == NotificationDeliveryState.Pending)
        {
            writer.WriteString("nextAttemptAt", delivery.NextAttemptAt.ToUniversalTime());
        }
        else
        {
            writer.WriteNull("nextAttemptAt");
        }

        if (delivery.LastError is { } lastError)
        {
            writer.WriteString("lastError", lastError);
        }
        else
        {
            writer.WriteNull("lastError");
        }

        writer.WriteString("node", delivery.Node);
        writer.WriteEndObject();
    }

    private static string? FindRuleProblem(IReadOnlyDictionary<string, string> values, out string rule)
    {
        if (!values.TryGetValue("rule", out var given))
        {
            rule = string.Empty;
            return "The body has no rule; give the notification rule's name.";
        }

        rule = given;
        return NewJob.FindIdentifierProblem(rule, NotificationRule.MaxNameLength) is { } problem
            ? $"The body's rule is not a notification rule name a store keeps. {problem}"
            : null;
    }

    private static void WriteRule(Utf8JsonWriter writer, PublishedNotificationRule published)
    {
        var rule = published.Rule;
        writer.WriteStartObject();
        writer.WriteString("name", rule.Name);
        writer.WriteString("trigger", TriggerText(rule.Trigger));
        writer.WriteString("channel", rule.Channel);
        if (rule.Threshold is { } threshold)
        {
            writer.WriteNumber("threshold", threshold);
        }
        else
        {
            writer.WriteNull("threshold");
        }

        WriteDuration(writer, "window", rule.Window);
        WriteDuration(writer, "tolerance", rule.Tolerance);
        if (rule.Template is { } template)
        {
            writer.WriteString("template", template);
        }
        else
        {
            writer.WriteNull("template");
        }

        writer.WriteString("cooldown", DurationText(rule.Cooldown));
        writer.WriteString("origin", OriginText(published.Origin));
        writer.WriteBoolean("overridesConfiguration", published.OverridesConfiguration);
        writer.WriteEndObject();
    }

    private static void WriteDuration(Utf8JsonWriter writer, string name, TimeSpan? duration)
    {
        if (duration is { } value)
        {
            writer.WriteString(name, DurationText(value));
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}
