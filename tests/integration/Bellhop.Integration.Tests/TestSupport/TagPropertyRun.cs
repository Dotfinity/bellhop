using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// One random run of the tag property on a node of the caller's: random jobs given random tags by their options,
/// their type's attributes, enqueue middleware and their handlers, singly and in bulk; once every job has run, each
/// carries exactly the tags of its sources, each once, and for every tag the index's paged query, its count and the jobs
/// list filtered by the tag give exactly the jobs carrying it. The same run drives the in-memory and PostgreSQL stores.
/// </summary>
/// <remarks>
/// Each source used is counted in the dictionary the caller passes, so its test can assert every source was exercised.
/// </remarks>
internal sealed class TagPropertyRun
{
    /// <summary>The sources a run counts, each of which its test expects to see.</summary>
    public static readonly string[] Sources = ["options", "attribute", "middleware", "handler", "bulk"];

    private static readonly string[] _universe = ["a", "b", "k", "k:1", "k:2", TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag];

    private readonly Random _random;
    private readonly ConcurrentDictionary<string, int> _seen;
    private readonly ConcurrentDictionary<string, (string[] Middleware, string[] Handler)> _plans = new(StringComparer.Ordinal);

    public TagPropertyRun(Random random, ConcurrentDictionary<string, int> seen)
    {
        _random = random;
        _seen = seen;
        Script = new FlowScript
        {
            Default = async (label, ctx, _, ct) =>
            {
                foreach (var tag in _plans[label].Handler)
                {
                    await ctx.AddTagAsync(tag, ct);
                }
            },
        };
        Middleware = new RecordingEnqueueMiddleware("plan", (ctx, _) =>
        {
            var label = ctx.Job switch { FlowJob f => f.Label, TaggedFlowJob t => t.Label, _ => throw new InvalidOperationException("not a flow job") };
            foreach (var tag in _plans[label].Middleware)
            {
                ctx.AddTag(tag);
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>What the flow jobs' handlers run: each adds the tags this run planned for its job.</summary>
    public FlowScript Script { get; }

    /// <summary>The enqueue middleware the node must run: it adds the tags this run planned for each job.</summary>
    public IEnqueueMiddleware Middleware { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Enqueues <paramref name="minJobs"/> to <paramref name="maxJobs"/> jobs through <paramref name="client"/>, has
    /// <paramref name="runUntilSucceeded"/> run the node until every one has succeeded, then checks them through
    /// <paramref name="store"/>.
    /// </summary>
    public async Task RunAsync(
        IJobClient client, IJobStore store, int minJobs, int maxJobs, Func<IReadOnlyCollection<JobId>, Task> runUntilSucceeded)
    {
        var expected = new Dictionary<JobId, HashSet<string>>();
        var count = _random.Next(minJobs, maxJobs + 1);
        var bulk = new List<(FlowJob Job, string[] Options, HashSet<string> Tags)>();
        for (var i = 0; i < count; i++)
        {
            var label = $"job-{i}";
            var attributed = _random.Next(3) == 0;
            var options = Pick();
            _plans[label] = (Pick(), Pick());
            var tags = new HashSet<string>(options.Concat(_plans[label].Middleware).Concat(_plans[label].Handler), StringComparer.Ordinal);
            Seen("options", options.Length > 0);
            Seen("middleware", _plans[label].Middleware.Length > 0);
            Seen("handler", _plans[label].Handler.Length > 0);
            Seen("attribute", attributed);
            if (attributed)
            {
                tags.UnionWith([TaggedFlowJob.TeamTag, TaggedFlowJob.AreaTag]);
                var id = (await client.EnqueueAsync(new TaggedFlowJob(label), new EnqueueOptions { Tags = options }, Ct)).JobId;
                expected[id] = tags;
            }
            else if (_random.Chance())
            {
                bulk.Add((new FlowJob(label), options, tags));
                Seen("bulk", true);
            }
            else
            {
                var id = (await client.EnqueueAsync(new FlowJob(label), new EnqueueOptions { Tags = options }, Ct)).JobId;
                expected[id] = tags;
            }
        }

        if (bulk.Count > 0)
        {
            var options = bulk.ToDictionary(b => b.Job, b => b.Options);
            var results = await client.EnqueueManyAsync(bulk.Select(b => b.Job), job => new EnqueueOptions { Tags = options[job] }, Ct);
            for (var i = 0; i < bulk.Count; i++)
            {
                expected[results[i].JobId] = bulk[i].Tags;
            }
        }

        await runUntilSucceeded(expected.Keys);

        foreach (var (id, tags) in expected)
        {
            var job = await store.GetJobAsync(id, Ct) ?? throw new InvalidOperationException($"The store has no job {id}.");
            job.Tags.Should().BeEquivalentTo(tags, $"job {id} carries the tags of all four sources, each once");
            job.Tags.Should().OnlyHaveUniqueItems();
        }

        foreach (var tag in _universe.Append("absent"))
        {
            var carrying = expected.Where(e => e.Value.Contains(tag)).Select(e => e.Key).ToList();
            var indexed = await store.IndexedAsync(IJobIndex.TagIndex, tag, pageSize: _random.Next(1, 6));
            indexed.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(carrying, $"the index files exactly the jobs carrying {tag}");
            (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(carrying.Count, $"the count for {tag} is the number of jobs carrying it");
            var listed = await ListedAsync(store, tag, _random.Next(1, 6));
            listed.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(carrying, $"the jobs list filtered by {tag} shows exactly the jobs carrying it");
        }
    }

    /// <summary>Every job the jobs list filtered by the tag shows, read in pages of <paramref name="pageSize"/>.</summary>
    private static async Task<IReadOnlyList<JobId>> ListedAsync(IJobStore store, string tag, int pageSize)
    {
        var ids = new List<JobId>();
        JobId? after = null;
        while (true)
        {
            var page = await store.QueryJobsAsync(new JobQuery(tag: tag), new JobIndexPage(pageSize, after), Ct);
            ids.AddRange(page.Select(j => j.Id));
            if (page.Count < pageSize)
            {
                return ids;
            }

            after = page[^1].Id;
        }
    }

    /// <summary>Up to three tags of the universe, a repeat now and then, for one source.</summary>
    private string[] Pick() => [.. Enumerable.Range(0, _random.Next(0, 4)).Select(_ => _random.Pick(_universe))];

    private void Seen(string source, bool used)
    {
        if (used)
        {
            _seen.AddOrUpdate(source, 1, (_, n) => n + 1);
        }
    }
}
