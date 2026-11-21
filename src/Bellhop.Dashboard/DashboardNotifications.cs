using System.Globalization;
using System.Text.Json;
using Bellhop.Notifications;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard;

/// <summary>
/// The JSON API's notifications: which node holds the notification lease, and the rules the lease holder last published
/// to the store, read as <see cref="DashboardStoreReads"/> says. The rules are the holder's, not this node's, so a node
/// that only serves the dashboard lists what the alerts node evaluates.
/// </summary>
internal sealed class DashboardNotifications(DashboardStoreReads reads)
{
    /// <summary><c>GET {path}/api/notifications</c>.</summary>
    public Task WriteAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var lease = await reads.ReadAsync(store.GetNotificationLeaseAsync, ct).ConfigureAwait(false);
            var published = await reads.ReadAsync(store.GetNotificationRulesAsync, ct).ConfigureAwait(false);
            await reads.RespondAsync(context, writer => Write(writer, lease, published)).ConfigureAwait(false);
        });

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

    /// <summary>A rule's duration as configuration takes it: [d.]hh:mm:ss[.fffffff].</summary>
    public static string DurationText(TimeSpan duration) => duration.ToString("c", CultureInfo.InvariantCulture);

    // The lease's token is the fencing credential of every write made under it, so only its holder and expiry are written.
    private static void Write(Utf8JsonWriter writer, NotificationLease? lease, NotificationRuleSet? published)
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

        writer.WriteEndObject();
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
