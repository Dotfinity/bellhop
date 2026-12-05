using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>The job of the one-second recurring schedule whose punctuality is measured.</summary>
[JobName("bellhop-benchmark.cron-tick")]
public sealed record CronTick : IJob;
