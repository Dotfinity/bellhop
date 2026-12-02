using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Dashboard;

/// <summary>
/// What a job's detail shows, read from the store: the job, its history, its captured log and its first children, of
/// which there may be one more than the detail lists, which only says more follow.
/// </summary>
internal sealed record JobView(JobInfo Job, IReadOnlyList<JobTransition> History, JobLog Log, IReadOnlyList<JobSummary> Children);
