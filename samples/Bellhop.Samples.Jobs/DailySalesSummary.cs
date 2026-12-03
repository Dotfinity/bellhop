using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Samples.Jobs;

/// <summary>Sends the summary of the previous day's sales, every day at 06:00 UTC.</summary>
[JobName("daily-sales-summary")]
[Recurring("daily-sales-summary", "0 6 * * *")]
public sealed record DailySalesSummary : IJob;
