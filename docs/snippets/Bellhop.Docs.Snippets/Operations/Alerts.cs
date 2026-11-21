using Bellhop.Notifications;

namespace Bellhop.Docs.Snippets.Operations;

/// <summary>The alerts registration snippet, wrapped in a method that gives it its builder.</summary>
public static class Alerts
{
    /// <summary>Registers the client and the alerts, with a queue-depth rule and the channel it notifies defined in code.</summary>
    /// <param name="bellhop">The Bellhop builder.</param>
    public static void Register(BellhopBuilder bellhop)
    {
        ArgumentNullException.ThrowIfNull(bellhop);

        #region alerts-registration
        bellhop.AddClient().AddAlerts(alerts => alerts
            .AddRule(new NotificationRule
            {
                Name = "backlog",
                Trigger = NotificationTrigger.QueueDepth,
                Threshold = 500,
                Channel = "ops-pager",
                Cooldown = TimeSpan.FromMinutes(30),
            })
            .AddChannel(new NotificationChannel
            {
                Name = "ops-pager",
                Type = NotificationChannelType.Logger,
            }));
        #endregion
    }
}
