namespace Bellhop.Notifications;

/// <summary>A notification delivery as the store keeps it: one notification for one rule and subject.</summary>
public sealed record NotificationDelivery
{
    /// <summary>The subject of every test delivery.</summary>
    public const string TestSubject = "test";

    /// <summary>The subject of every digest.</summary>
    public const string DigestSubject = "digest";

    /// <summary>Gets its id, given by the store: greater than every id the store gave before.</summary>
    public required long Id { get; init; }

    /// <summary>Gets the name of the rule it is for.</summary>
    public required string Rule { get; init; }

    /// <summary>Gets what it is about.</summary>
    public required string Subject { get; init; }

    /// <summary>Gets its state.</summary>
    public required NotificationDeliveryState State { get; init; }

    /// <summary>Gets whether it is a test delivery.</summary>
    public bool IsTest { get; init; }

    /// <summary>Gets whether it is a digest.</summary>
    public bool IsDigest { get; init; }

    /// <summary>
    /// Gets whether it was suppressed by its rule's cap rather than as a duplicate within its subject's cooldown, and so
    /// is listed in the digest of its rule cooldown; false for every other delivery.
    /// </summary>
    public bool IsCapped { get; init; }

    /// <summary>
    /// Gets what a digest says; null for every other delivery, and for a digest created with
    /// <see cref="Storage.IJobStore.CreateNotificationDeliveryAsync"/>.
    /// </summary>
    public NotificationDigest? Digest { get; init; }

    /// <summary>Gets the attempts made to send it.</summary>
    public int Attempts { get; init; }

    /// <summary>Gets when it was created, by the store's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when it was last written, by the store's clock.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>
    /// Gets the id of the node that last wrote it, which held the notification lease when it did; for a test delivery no
    /// node has attempted yet, the node whose dashboard requested it.
    /// </summary>
    public required string Node { get; init; }

    /// <summary>
    /// Gets when a pending delivery is next due to be attempted, by the store's clock: when it was created, then when its
    /// last write said. Once the delivery is final, the value it had when it was last written.
    /// </summary>
    public DateTimeOffset NextAttemptAt { get; init; }

    /// <summary>
    /// Gets why its last failed attempt failed, naming at most the channel's host and never its URL; null while no attempt
    /// has failed.
    /// </summary>
    public string? LastError { get; init; }
}
