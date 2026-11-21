using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The handler the carbon-aware snippet's job needs to be registered.</summary>
public sealed class RecalculateRecommendationsHandler : IJobHandler<RecalculateRecommendations>
{
    /// <inheritdoc />
    public Task HandleAsync(RecalculateRecommendations job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
