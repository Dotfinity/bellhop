using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The handler the time-zone snippet's job needs to be registered.</summary>
public sealed class NightlyReportHandler : IJobHandler<NightlyReport>
{
    /// <inheritdoc />
    public Task HandleAsync(NightlyReport job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
