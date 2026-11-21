using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The handler the lock snippet's job needs to be registered.</summary>
public sealed class RebuildReportsHandler : IJobHandler<RebuildReports>
{
    /// <inheritdoc />
    public Task HandleAsync(RebuildReports job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
