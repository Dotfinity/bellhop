using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The handler the misfire snippet's job needs to be registered.</summary>
public sealed class HourlyRollupHandler : IJobHandler<HourlyRollup>
{
    /// <inheritdoc />
    public Task HandleAsync(HourlyRollup job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
