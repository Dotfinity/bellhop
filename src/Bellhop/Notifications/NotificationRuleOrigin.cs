namespace Bellhop.Notifications;

/// <summary>Where a notification rule was defined.</summary>
public enum NotificationRuleOrigin
{
    /// <summary>In code, with <see cref="BellhopAlertsBuilder.AddRule"/>.</summary>
    Code = 0,

    /// <summary>In configuration, under <c>Bellhop:Notifications:Rules</c>.</summary>
    Configuration = 1,
}
