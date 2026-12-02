using System.Collections.Frozen;
using Bellhop.Storage;

namespace Bellhop.Notifications;

/// <summary>
/// One evaluation of a rule that the lease holder asks the store to make: the rule, and the node's settings that decide
/// what its firings create.
/// </summary>
public sealed record NotificationEvaluation
{
    /// <summary>The most events or subjects one evaluation may fire.</summary>
    public const int MaxFiringsLimit = 1000;

    /// <summary>Gets the rule to evaluate; a valid rule, as <see cref="NotificationRule"/> describes one.</summary>
    public required NotificationRule Rule { get; init; }

    /// <summary>
    /// Gets the most deliveries the rule creates Pending within one rule cooldown, at least 1: the evaluating node's
    /// <see cref="BellhopOptions.NotificationMaxDeliveriesPerCooldown"/>.
    /// </summary>
    public required int MaxDeliveriesPerCooldown { get; init; }

    /// <summary>
    /// Gets how long a node may go without a heartbeat before it is reported lost, more than zero: the evaluating node's
    /// <see cref="BellhopOptions.NodeLostAfter"/>. Only <see cref="NotificationTrigger.NodeLost"/> reads it.
    /// </summary>
    public required TimeSpan NodeLostAfter { get; init; }

    /// <summary>
    /// Gets the most events, or the most subjects, one evaluation reads and fires, from 1 to <see cref="MaxFiringsLimit"/>;
    /// the rest wait for the next evaluation.
    /// </summary>
    public required int MaxFirings { get; init; }

    /// <summary>
    /// The reasons that end a failed attempt for the alerts: a lease expiry (<see cref="JobTransitionReason.Interrupted"/>)
    /// is not the attempt's failure, a release at shutdown takes the attempt back, and a cancellation fails nothing.
    /// </summary>
    internal static FrozenSet<JobTransitionReason> FailedAttemptReasons { get; } =
        JobCounts.FailedAttemptReasons.Where(static reason => reason != JobTransitionReason.Interrupted).ToFrozenSet();

    /// <summary>Whether the trigger watches events, each alerted once per rule name from its version's start.</summary>
    internal static bool WatchesEvents(NotificationTrigger trigger) =>
        trigger is NotificationTrigger.DeadLettered or NotificationTrigger.RepeatedFailures or NotificationTrigger.RecurringLate
            or NotificationTrigger.NodeLost;

    /// <summary>Whether the trigger watches a condition read again at every evaluation; RecurringLate watches both.</summary>
    internal static bool WatchesConditions(NotificationTrigger trigger) =>
        trigger is NotificationTrigger.FailureRate or NotificationTrigger.QueueDepth or NotificationTrigger.ThrottleStarved
            or NotificationTrigger.RecurringLate;

    /// <summary>Checks an evaluation a store is asked to make, as every store does before it reads or writes.</summary>
    /// <exception cref="ArgumentNullException">The evaluation or its rule is null.</exception>
    /// <exception cref="ArgumentException">
    /// Its rule is not valid, its cap is less than 1, its NodeLostAfter is not more than zero and at most
    /// <see cref="NotificationRule.MaxDuration"/>, or its MaxFirings is not from 1 to <see cref="MaxFiringsLimit"/>.
    /// </exception>
    internal static void Validate(NotificationEvaluation evaluation, string paramName)
    {
        ArgumentNullException.ThrowIfNull(evaluation, paramName);
        ArgumentNullException.ThrowIfNull(evaluation.Rule, paramName);
        if (evaluation.Rule.FindProblem() is { } problem)
        {
            throw new ArgumentException($"The evaluation's rule {problem}", paramName);
        }

        if (evaluation.MaxDeliveriesPerCooldown < 1)
        {
            throw new ArgumentException("An evaluation's MaxDeliveriesPerCooldown is at least 1.", paramName);
        }

        if (evaluation.NodeLostAfter <= TimeSpan.Zero || evaluation.NodeLostAfter > NotificationRule.MaxDuration)
        {
            throw new ArgumentException($"An evaluation's NodeLostAfter is more than zero and at most {NotificationRule.MaxDuration}.", paramName);
        }

        if (evaluation.MaxFirings is < 1 or > MaxFiringsLimit)
        {
            throw new ArgumentException($"An evaluation's MaxFirings is from 1 to {MaxFiringsLimit}.", paramName);
        }
    }
}
