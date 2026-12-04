using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Views;

/// <summary>
/// What a job's detail shows, read from the store: the job, its history, its captured log, its first children, of which
/// there may be one more than the detail lists, which only says more follow, its parent and its batch, each null when the
/// job has none or it is no longer stored.
/// </summary>
internal sealed record JobView(
    JobInfo Job,
    IReadOnlyList<JobTransition> History,
    JobLog Log,
    IReadOnlyList<JobSummary> Children,
    JobInfo? Parent,
    BatchInfo? Batch);
