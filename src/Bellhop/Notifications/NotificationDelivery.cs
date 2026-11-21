namespace Bellhop.Notifications;

/// <summary>A notification delivery as the store keeps it: one notification for one rule and subject.</summary>
public sealed record NotificationDelivery
{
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

    /// <summary>Gets the attempts made to send it.</summary>
    public int Attempts { get; init; }

    /// <summary>Gets when it was created, by the store's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when it was last written, by the store's clock.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Gets the id of the node that last wrote it, which held the notification lease when it did.</summary>
    public required string Node { get; init; }
}
