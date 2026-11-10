using Bellhop.Scheduling;

namespace Bellhop.Jobs;

/// <summary>
/// A recurring job declared in code: its schedule, the payload each run gets (null for none) and how the schedule
/// is evaluated.
/// </summary>
internal sealed record RecurringDefinition(ISchedule Schedule, object? Job = null, RecurringJobOptions? Options = null)
{
    public RecurringJobOptions Options { get; } = Options ?? RecurringJobOptions.Default;
}
