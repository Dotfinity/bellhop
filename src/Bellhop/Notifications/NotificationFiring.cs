namespace Bellhop.Notifications;

/// <summary>
/// A rule's firing for one subject: what it asks the store to create, Pending or Suppressed as the rule's cooldowns and
/// cap decide.
/// </summary>
internal sealed record NotificationFiring
{
    /// <summary>Gets the name of the rule that fired.</summary>
    public required string Rule { get; init; }

    /// <summary>Gets what the rule fired for, such as a job's id, a job name, a queue or a node.</summary>
    public required string Subject { get; init; }

    /// <summary>Gets the rule's cooldown: the length of the subject cooldown and of the rule cooldown a firing opens.</summary>
    public required TimeSpan Cooldown { get; init; }

    /// <summary>Gets the most deliveries the rule creates Pending within one rule cooldown, at least 1.</summary>
    public required int MaxDeliveriesPerCooldown { get; init; }
}
