namespace Bellhop.Notifications;

/// <summary>Where a notification delivery is in its life: created as pending or suppressed, and pending until it is sent or fails.</summary>
public enum NotificationDeliveryState
{
    /// <summary>Waiting to be sent, or to be retried.</summary>
    Pending = 0,

    /// <summary>Its channel accepted the message. Final.</summary>
    Sent = 1,

    /// <summary>Recorded but never sent, because a cooldown or the rule's cap held it back. Final.</summary>
    Suppressed = 2,

    /// <summary>Its channel refused it, or could not be reached, on every attempt. Final.</summary>
    Failed = 3,
}
