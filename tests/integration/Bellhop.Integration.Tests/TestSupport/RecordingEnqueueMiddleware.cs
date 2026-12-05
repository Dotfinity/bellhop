using System.Collections.Concurrent;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Enqueue middleware that records what it saw of each job, in the order it ran, then runs the test's stamp on it.
/// </summary>
/// <param name="name">Its name in <see cref="Order"/>, which middleware registered on one node can share.</param>
/// <param name="stamp">What it does to each job; nothing when null.</param>
/// <param name="order">The order every middleware sharing it ran in, by name; a list of its own when null.</param>
public sealed class RecordingEnqueueMiddleware(
    string name, Func<EnqueueContext, CancellationToken, Task>? stamp = null, ConcurrentQueue<string>? order = null) : IEnqueueMiddleware
{
    private readonly ConcurrentQueue<Seen> _seen = new();

    public ConcurrentQueue<string> Order { get; } = order ?? new();

    public IReadOnlyList<Seen> Jobs => [.. _seen];

    public async Task OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct)
    {
        Order.Enqueue(name);
        _seen.Enqueue(new Seen(ctx.Job, ctx.JobType, ctx.JobName, ctx.Queue, ctx.ParentId, ctx.CorrelationId, [.. ctx.Tags]));
        if (stamp is not null)
        {
            await stamp(ctx, ct);
        }
    }

    /// <summary>One job as the middleware saw it before its stamp.</summary>
    public sealed record Seen(object Job, Type JobType, string JobName, string Queue, JobId? ParentId, string CorrelationId, IReadOnlyList<string> Tags);
}
