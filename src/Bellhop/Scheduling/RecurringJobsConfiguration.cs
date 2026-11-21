namespace Bellhop.Scheduling;

/// <summary>
/// The recurring jobs of configuration section <c>Bellhop:RecurringJobs</c> as read, one entry per job, before any is
/// checked. Read through IOptionsMonitor, so a reload of the configuration gives a new instance.
/// </summary>
internal sealed class RecurringJobsConfiguration
{
    /// <summary>The configuration section the recurring jobs are read from: one child section per job, named after it.</summary>
    public const string SectionPath = "Bellhop:RecurringJobs";

    /// <summary>The entries, in the order configuration lists them.</summary>
    public List<RecurringJobEntry> Entries { get; } = [];
}
