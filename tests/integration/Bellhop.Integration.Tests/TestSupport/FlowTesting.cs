using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.TestSupport;

/// <summary>A job whose handler runs the step its <see cref="FlowScript"/> holds for its label, if any.</summary>
public sealed record FlowJob(string Label) : IJob;

/// <summary>A <see cref="FlowJob"/> whose type carries two tags.</summary>
[Tag(TaggedFlowJob.TeamTag)]
[Tag(TaggedFlowJob.AreaTag)]
public sealed record TaggedFlowJob(string Label) : IJob
{
    public const string TeamTag = "team:payments";

    public const string AreaTag = "billing";
}

/// <summary>
/// What the flow jobs' handlers do and saw: each run records its context under the job's label, then runs the step set
/// for that label, or <see cref="Default"/> when none is.
/// </summary>
public sealed class FlowScript
{
    private readonly ConcurrentDictionary<string, Func<JobContext, IJobClient, CancellationToken, Task>> _steps = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _ran = new();

    /// <summary>The step of every label that has none of its own, given the label.</summary>
    public Func<string, JobContext, IJobClient, CancellationToken, Task>? Default { get; set; }

    /// <summary>The context of each label's last run.</summary>
    public ConcurrentDictionary<string, JobContext> Contexts { get; } = new(StringComparer.Ordinal);

    /// <summary>The tags each label's last run saw on its context when it started.</summary>
    public ConcurrentDictionary<string, IReadOnlyList<string>> TagsAtStart { get; } = new(StringComparer.Ordinal);

    /// <summary>The labels whose handlers ran, once per run, in the order they started.</summary>
    public IReadOnlyList<string> Ran => [.. _ran];

    public FlowScript On(string label, Func<JobContext, IJobClient, CancellationToken, Task> step)
    {
        _steps[label] = step;
        return this;
    }

    public async Task RunAsync(string label, JobContext ctx, IJobClient client, CancellationToken ct)
    {
        Contexts[label] = ctx;
        TagsAtStart[label] = ctx.Tags;
        _ran.Enqueue(label);
        if (_steps.TryGetValue(label, out var step))
        {
            await step(ctx, client, ct);
        }
        else if (Default is { } any)
        {
            await any(label, ctx, client, ct);
        }
    }
}

public sealed class FlowJobHandler(FlowScript script, IJobClient client) : IJobHandler<FlowJob>
{
    public Task HandleAsync(FlowJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, ctx, client, ct);
}

public sealed class TaggedFlowJobHandler(FlowScript script, IJobClient client) : IJobHandler<TaggedFlowJob>
{
    public Task HandleAsync(TaggedFlowJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, ctx, client, ct);
}

internal static class FlowTesting
{
    /// <summary>Registers the flow jobs on a node, with the script their handlers run.</summary>
    public static BellhopBuilder AddFlowJobs(this BellhopBuilder bellhop, FlowScript script)
    {
        bellhop.Services.AddSingleton(script);
        return bellhop.AddJob<FlowJob, FlowJobHandler>().AddJob<TaggedFlowJob, TaggedFlowJobHandler>();
    }

    /// <summary>Every job the index files under the value, read in pages of <paramref name="pageSize"/>.</summary>
    public static async Task<IReadOnlyList<JobId>> IndexedAsync(this IJobIndex index, string name, string value, int pageSize = JobIndexPage.MaxSize)
    {
        var ids = new List<JobId>();
        JobId? after = null;
        while (true)
        {
            var page = await index.QueryAsync(name, value, new JobIndexPage(pageSize, after), TestContext.Current.CancellationToken);
            ids.AddRange(page);
            if (page.Count < pageSize)
            {
                return ids;
            }

            after = page[^1];
        }
    }

    /// <summary>Every job the index files under the tag.</summary>
    public static Task<IReadOnlyList<JobId>> TaggedAsync(this IJobIndex index, string tag) => index.IndexedAsync(IJobIndex.TagIndex, tag);

    /// <summary>Every job the index files under the correlation id.</summary>
    public static Task<IReadOnlyList<JobId>> CorrelatedAsync(this IJobIndex index, string correlationId) =>
        index.IndexedAsync(IJobIndex.CorrelationIdIndex, correlationId);
}
