using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The handler the timeout snippets' job needs to be registered.</summary>
public sealed class RebuildSearchIndexHandler : IJobHandler<RebuildSearchIndex>
{
    /// <inheritdoc />
    public Task HandleAsync(RebuildSearchIndex job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
