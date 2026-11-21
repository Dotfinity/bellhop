using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Docs.Snippets.Concepts;

#region misfire-run-all
[JobName("hourly-rollup")]
[Recurring("hourly-rollup", "0 * * * *", MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 24, OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 24)]
public sealed record HourlyRollup : IJob;
#endregion
