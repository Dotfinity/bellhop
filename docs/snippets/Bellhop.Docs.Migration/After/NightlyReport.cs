using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Docs.Migration.After;

#region bellhop-recurring
[JobName("nightly-report")]
[Recurring("nightly-report", "0 3 * * *", TimeMode = TimeMode.Local, TimeZone = "Europe/Sofia")]
public sealed record NightlyReport : IJob;
#endregion
