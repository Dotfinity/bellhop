// A recurring job, declared where it lives
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;

[JobName("nightly-cleanup")]
[Recurring("nightly-cleanup", "0 3 * * *", TimeMode = TimeMode.Local, TimeZone = "Europe/Sofia", OverlapPolicy = OverlapPolicy.Skip)]
public sealed record NightlyCleanup : IJob;
