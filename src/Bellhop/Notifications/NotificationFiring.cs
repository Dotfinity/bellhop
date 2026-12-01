using Bellhop.Storage;

namespace Bellhop.Notifications;

/// <summary>
/// A rule's firing for one subject: what it asks the store to create, Pending or Suppressed as the rule's cooldowns and
/// cap decide.
/// </summary>
public sealed record NotificationFiring
{
    /// <summary>Gets the name of the rule that fired.</summary>
    public required string Rule { get; init; }

    /// <summary>Gets what the rule fired for, such as a job's id, a job name, a queue or a node.</summary>
    public required string Subject { get; init; }

    /// <summary>Gets the rule's cooldown: the length of the subject cooldown and of the rule cooldown a firing opens.</summary>
    public required TimeSpan Cooldown { get; init; }

    /// <summary>Gets the most deliveries the rule creates Pending within one rule cooldown, at least 1.</summary>
    public required int MaxDeliveriesPerCooldown { get; init; }

    /// <summary>Checks a firing a store is asked to decide, as every store does before it writes.</summary>
    /// <exception cref="ArgumentNullException">The firing, its rule or its subject is null.</exception>
    /// <exception cref="ArgumentException">
    /// Its rule or subject is not text a store keeps, its cooldown is not more than zero and at most
    /// <see cref="NotificationRule.MaxDuration"/>, or its cap is less than 1.
    /// </exception>
    internal static void Validate(NotificationFiring firing, string paramName)
    {
        ArgumentNullException.ThrowIfNull(firing, paramName);
        ArgumentNullException.ThrowIfNull(firing.Rule, paramName);
        ArgumentNullException.ThrowIfNull(firing.Subject, paramName);
        if (StoreText.FindProblem(firing.Rule, NewNotificationDelivery.MaxTextLength, allowBlank: false) is { } ruleProblem)
        {
            throw new ArgumentException($"The firing's rule is not valid. {ruleProblem}", paramName);
        }

        if (StoreText.FindProblem(firing.Subject, NewNotificationDelivery.MaxTextLength, allowBlank: false) is { } subjectProblem)
        {
            throw new ArgumentException($"The firing's subject is not valid. {subjectProblem}", paramName);
        }

        if (firing.Cooldown <= TimeSpan.Zero || firing.Cooldown > NotificationRule.MaxDuration)
        {
            throw new ArgumentException($"A firing's cooldown is more than zero and at most {NotificationRule.MaxDuration}.", paramName);
        }

        if (firing.MaxDeliveriesPerCooldown < 1)
        {
            throw new ArgumentException("A firing's MaxDeliveriesPerCooldown is at least 1.", paramName);
        }
    }
}
