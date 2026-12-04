using Bellhop.Scheduling;

namespace Bellhop.Dashboard.Views;

/// <summary>A stored recurring job as the recurring page shows it.</summary>
/// <param name="Job">The job as the store has it.</param>
/// <param name="NextRuns">Its next runs, each in its own zone's offset; empty when it has none, or they cannot be computed.</param>
/// <param name="NextRunsProblem">Why this node cannot compute the next runs; null when it can.</param>
/// <param name="LastOutcome">Its last outcome; null while none is recorded.</param>
internal sealed record RecurringJobView(
    RecurringJobRecord Job, IReadOnlyList<DateTimeOffset> NextRuns, string? NextRunsProblem, RecurringJobOutcome? LastOutcome);
