namespace Bellhop.Notifications;

/// <summary>What one evaluation of a rule did in the store.</summary>
public sealed record NotificationEvaluationResult
{
    /// <summary>
    /// Gets whether this evaluation recorded the rule's name and event settings, which the store had no record of: the
    /// rule starts at the store's present, so nothing it watches that the store recorded before is alerted by it, and
    /// this evaluation fired nothing.
    /// </summary>
    public required bool Started { get; init; }

    /// <summary>Gets the deliveries the evaluation created, Pending or Suppressed, in the order it created them.</summary>
    public required IReadOnlyList<NotificationDelivery> Deliveries { get; init; }

    /// <summary>
    /// Gets whether the evaluation stopped at <see cref="NotificationEvaluation.MaxFirings"/>, so another evaluation may
    /// find more to fire now.
    /// </summary>
    public required bool More { get; init; }
}
