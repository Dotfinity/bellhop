namespace Bellhop.Scheduling;

/// <summary>What one pass of the <see cref="RecurringTrigger"/> tells its duty about when to run the next.</summary>
/// <param name="RunAgain">
/// Whether to run again at once: a full batch was due, a write lost and its job is to be read again, or a write covered
/// only some of its job's due instants.
/// </param>
/// <param name="NextDueAt">
/// The earliest time, by this node's clock, at which a job the pass handled falls due again; null when the pass learned
/// of none. Jobs the pass did not read can fall due sooner, so it is not the next due instant of the store.
/// </param>
internal readonly record struct TriggerPass(bool RunAgain, DateTimeOffset? NextDueAt);
