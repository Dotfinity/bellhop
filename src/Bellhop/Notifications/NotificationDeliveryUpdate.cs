using Bellhop.Storage;

namespace Bellhop.Notifications;

/// <summary>A change of a pending notification delivery: another attempt, or its end as sent or failed.</summary>
public sealed record NotificationDeliveryUpdate
{
    /// <summary>The longest <see cref="LastError"/> a store keeps.</summary>
    public const int MaxErrorLength = 1000;

    /// <summary>The longest <see cref="RetryAfter"/>.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromDays(1);

    /// <summary>Gets the delivery's id.</summary>
    public required long Id { get; init; }

    /// <summary>
    /// Gets its new state: <see cref="NotificationDeliveryState.Pending"/> while it is retried,
    /// <see cref="NotificationDeliveryState.Sent"/> or <see cref="NotificationDeliveryState.Failed"/>.
    /// </summary>
    public required NotificationDeliveryState State { get; init; }

    /// <summary>Gets the attempts made so far, at least 0.</summary>
    public int Attempts { get; init; }

    /// <summary>
    /// Gets how long after the store's time of this write a delivery that stays pending is next due: from 0, due at once,
    /// up to <see cref="MaxRetryAfter"/>. A delivery that becomes sent or failed keeps the due time it had.
    /// </summary>
    public TimeSpan RetryAfter { get; init; }

    /// <summary>
    /// Gets why the last attempt failed, written in place of the earlier reason; null keeps the reason already stored. It
    /// names at most the channel's host, never its URL.
    /// </summary>
    public string? LastError { get; init; }

    /// <summary>Checks an update a store is asked to make, as every store does before it writes.</summary>
    /// <exception cref="ArgumentNullException">The update is null.</exception>
    /// <exception cref="ArgumentException">
    /// Its state is suppressed or not defined, its attempts are negative, its retry delay is negative or longer than
    /// <see cref="MaxRetryAfter"/>, or its error is not text a store keeps.
    /// </exception>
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

        if (update.RetryAfter < TimeSpan.Zero || update.RetryAfter > MaxRetryAfter)
        {
            throw new ArgumentException($"A delivery's retry delay is from 0 up to {MaxRetryAfter}, not {update.RetryAfter}.", paramName);
        }

        if (update.LastError is { } error && StoreText.FindProblem(error, MaxErrorLength, allowBlank: false) is { } problem)
        {
            throw new ArgumentException($"The delivery's error is not valid. {problem}", paramName);
        }
    }
}
