using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>Builds the nightly report through the application's report service.</summary>
/// <param name="reports">The application's report service.</param>
public sealed class NightlyReportHandler(IReportBuilder reports) : IJobHandler<NightlyReport>
{
    /// <inheritdoc />
    public Task HandleAsync(NightlyReport job, JobContext ctx, CancellationToken ct) => reports.BuildNightlyAsync(ct);
}
