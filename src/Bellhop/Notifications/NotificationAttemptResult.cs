namespace Bellhop.Notifications;

/// <summary>
/// What came of one attempt to send a delivery: accepted, or not, with the reason Bellhop wrote, which names at most
/// the channel's host.
/// </summary>
/// <param name="Reason">Why the channel did not accept the message; null when it did.</param>
/// <param name="IsFinal">Whether no later attempt can succeed, as for a destination the outbound rules refuse.</param>
internal sealed record NotificationAttemptResult(string? Reason, bool IsFinal)
{
    public static readonly NotificationAttemptResult Accepted = new(null, false);

    public bool IsAccepted => Reason is null;

    /// <summary>The channel did not accept the message; a later attempt may succeed.</summary>
    public static NotificationAttemptResult Rejected(string reason) => new(reason, false);

    /// <summary>The message was refused before it reached the channel, so no attempt can succeed.</summary>
    public static NotificationAttemptResult Refused(string reason) => new(reason, true);
}
