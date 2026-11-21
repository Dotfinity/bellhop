namespace Bellhop.Notifications;

/// <summary>A change of a pending notification delivery: another attempt, or its end as sent or failed.</summary>
public sealed record NotificationDeliveryUpdate
{
    /// <summary>Gets the delivery's id.</summary>
    public required long Id { get; init; }

    /// <summary>
    /// Gets its new state: <see cref="NotificationDeliveryState.Pending"/> while it is retried,
    /// <see cref="NotificationDeliveryState.Sent"/> or <see cref="NotificationDeliveryState.Failed"/>.
    /// </summary>
    public required NotificationDeliveryState State { get; init; }

    /// <summary>Gets the attempts made so far, at least 0.</summary>
    public int Attempts { get; init; }

    /// <summary>Checks an update a store is asked to make, as every store does before it writes.</summary>
    /// <exception cref="ArgumentNullException">The update is null.</exception>
    /// <exception cref="ArgumentException">Its state is suppressed or not defined, or its attempts are negative.</exception>
    internal static void Validate(NotificationDeliveryUpdate update, string paramName)
    {
        ArgumentNullException.ThrowIfNull(update, paramName);
        if (update.State is not (NotificationDeliveryState.Pending or NotificationDeliveryState.Sent or NotificationDeliveryState.Failed))
        {
            throw new ArgumentException($"A pending delivery stays pending, or becomes sent or failed, not {update.State}.", paramName);
        }

        if (update.Attempts < 0)
        {
            throw new ArgumentException($"A delivery's attempts are at least 0, not {update.Attempts}.", paramName);
        }
    }
}
