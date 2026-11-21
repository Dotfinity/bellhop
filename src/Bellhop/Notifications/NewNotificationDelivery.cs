using Bellhop.Storage;

namespace Bellhop.Notifications;

/// <summary>A notification delivery to create: for one rule and subject, pending or suppressed.</summary>
public sealed record NewNotificationDelivery
{
    /// <summary>The longest rule name and subject a delivery may have.</summary>
    public const int MaxTextLength = 500;

    /// <summary>Gets the name of the rule the delivery is for.</summary>
    public required string Rule { get; init; }

    /// <summary>Gets what the delivery is about, such as a job's id, a job name, a queue or a node.</summary>
    public required string Subject { get; init; }

    /// <summary>
    /// Gets the state it is created in: <see cref="NotificationDeliveryState.Pending"/> or
    /// <see cref="NotificationDeliveryState.Suppressed"/>.
    /// </summary>
    public NotificationDeliveryState State { get; init; }

    /// <summary>Gets whether it is a test delivery, which no cooldown holds back.</summary>
    public bool IsTest { get; init; }

    /// <summary>Gets whether it is the digest of the deliveries a rule's cap suppressed.</summary>
    public bool IsDigest { get; init; }

    /// <summary>Checks a delivery a store is asked to create, as every store does before it writes.</summary>
    /// <exception cref="ArgumentNullException">The delivery, its rule or its subject is null.</exception>
    /// <exception cref="ArgumentException">Its rule or subject is not text a store keeps, or its state is neither pending nor suppressed.</exception>
    internal static void Validate(NewNotificationDelivery delivery, string paramName)
    {
        ArgumentNullException.ThrowIfNull(delivery, paramName);
        ArgumentNullException.ThrowIfNull(delivery.Rule, paramName);
        ArgumentNullException.ThrowIfNull(delivery.Subject, paramName);
        if (StoreText.FindProblem(delivery.Rule, MaxTextLength, allowBlank: false) is { } ruleProblem)
        {
            throw new ArgumentException($"The delivery's rule is not valid. {ruleProblem}", paramName);
        }

        if (StoreText.FindProblem(delivery.Subject, MaxTextLength, allowBlank: false) is { } subjectProblem)
        {
            throw new ArgumentException($"The delivery's subject is not valid. {subjectProblem}", paramName);
        }

        if (delivery.State is not (NotificationDeliveryState.Pending or NotificationDeliveryState.Suppressed))
        {
            throw new ArgumentException($"A delivery is created pending or suppressed, not {delivery.State}.", paramName);
        }
    }
}
