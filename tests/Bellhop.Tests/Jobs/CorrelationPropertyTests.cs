using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Tests.Jobs.CorrelationIdTests;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// The correlation inheritance property over random trees of jobs: roots enqueued each under its own Activity, continuations and chains
/// created outside any handler, and handlers that enqueue, schedule, continue themselves, chain and batch. No accessor or
/// header is configured, and a child is created where no Activity of the test's is current, so capture has nothing of its
/// own to read there: every job with a parent carries its parent's correlation id, and every job of a batch its call's.
/// </summary>
public sealed class CorrelationPropertyTests
{
    private const int _seeds = 16;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Creation
    {
        Enqueue,
        Schedule,
        EnqueueMany,
        ContinueItself,
        Chain,
        Batch,
    }

    [Fact]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-168")]
    public async Task OverRandomTreesOfJobs_EveryJobWithAParentCarriesItsParentsCorrelationId()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        await RandomCases.ForAllAsync(_seeds, random => RunAsync(random, seen));

        foreach (var kind in Enum.GetNames<Creation>().Append("outside continuation").Append("outside chain"))
        {
            seen.GetValueOrDefault(kind).Should().BeGreaterThan(5, $"every way of creating a child is exercised; seen {string.Join(", ", seen)}");
        }
    }

    private static async Task RunAsync(Random random, Dictionary<string, int> seen)
    {
        var plan = new Plan(random, seen);
        var store = NewStore();
        var script = new FlowScript { Default = plan.RunAsync };
        await using var node = await StartAsync(store, script: script, worker: true);
        Activity.Current = null;

        var flows = new Dictionary<JobId, string>();
        var roots = new List<JobId>();
        for (var i = random.Next(2, 5); i > 0; i--)
        {
            using var request = new Activity("root-request").Start();
            var id = (await node.Client.EnqueueAsync(new FlowJob(plan.NewLabel(depth: 0)), ct: Ct)).JobId;
            flows[id] = request.TraceId.ToHexString();
            roots.Add(id);
        }

        for (var i = random.Next(0, 4); i > 0; i--)
        {
            var parent = random.Pick(roots);
            await node.Client.ContinueWithAsync(parent, new FlowJob(plan.NewLabel(depth: 1)), ContinuationCondition.OnCompletion, ct: Ct);
            plan.Count("outside continuation");
        }

        if (random.Chance())
        {
            using var request = new Activity("chain-request").Start();
            var steps = await node.Client.ChainAsync([.. Enumerable.Range(0, random.Next(2, 4)).Select(_ => new ChainStep(new FlowJob(plan.NewLabel(depth: 1))))], Ct);
            flows[steps[0].JobId] = request.TraceId.ToHexString();
            plan.Count("outside chain");
        }

        await node.RunUntilAsync(
            () => store.ListJobs() is var jobs && jobs.Count == plan.Expected && jobs.All(j => j.State is JobState.Succeeded or JobState.Scheduled),
            $"every planned job ({plan.Expected}) was created and ran, or waits for its time");

        var all = store.ListJobs().ToDictionary(j => j.Id);
        foreach (var (root, trace) in flows)
        {
            all[root].CorrelationId.Should().Be(trace, "a root captures its caller's Activity's trace id");
        }

        foreach (var job in all.Values.Where(j => j.ParentId is not null))
        {
            job.CorrelationId.Should().Be(all[job.ParentId!].CorrelationId, $"job {job.Id} has job {job.ParentId} as parent");
        }

        foreach (var batch in all.Values.Where(j => j.BatchId is not null).GroupBy(j => j.BatchId))
        {
            batch.Select(j => j.CorrelationId).Distinct().Should().ContainSingle($"every job of batch {batch.Key} has its call's id");
        }

        all.Values.Select(j => j.CorrelationId).Distinct().Should().HaveCount(flows.Count, "each flow has the id of its root and no other");
        flows.Values.Should().OnlyHaveUniqueItems();
    }

    /// <summary>
    /// The random tree: each label a handler runs has its creations decided when the label is made, so the number of jobs
    /// the run will hold is known before it ends.
    /// </summary>
    private sealed class Plan(Random random, Dictionary<string, int> seen)
    {
        private const int _maxDepth = 2;

        private readonly Dictionary<string, List<(Creation Kind, string[] Labels)>> _steps = new(StringComparer.Ordinal);
        private int _labels;

        /// <summary>How many jobs the run will hold once every handler has run.</summary>
        public int Expected { get; private set; }

        /// <summary>A label for a job about to be created, with the creations its handler will make, and counts the job.</summary>
        public string NewLabel(int depth, bool runs = true)
        {
            var label = $"job-{++_labels}";
            Expected++;
            var steps = new List<(Creation, string[])>();
            if (runs && depth < _maxDepth)
            {
                for (var i = random.Next(0, 3); i > 0; i--)
                {
                    var kind = (Creation)random.Next(Enum.GetValues<Creation>().Length);
                    var count = kind switch
                    {
                        Creation.EnqueueMany or Creation.Chain or Creation.Batch => random.Next(2, 4),
                        _ => 1,
                    };
                    var labels = Enumerable.Range(0, count).Select(_ => NewLabel(depth + 1, runs: kind != Creation.Schedule)).ToArray();
                    steps.Add((kind, labels));
                    Count(kind.ToString());
                }
            }

            lock (_steps)
            {
                _steps[label] = steps;
            }

            return label;
        }

        /// <summary>Counts one creation of the kind, for the coverage floor.</summary>
        public void Count(string kind)
        {
            lock (seen)
            {
                seen[kind] = seen.GetValueOrDefault(kind) + 1;
            }
        }

        public async Task RunAsync(string label, JobContext ctx, IJobClient client, CancellationToken ct)
        {
            List<(Creation Kind, string[] Labels)> steps;
            lock (_steps)
            {
                steps = _steps[label];
            }

            foreach (var (kind, labels) in steps)
            {
                var jobs = labels.Select(l => new FlowJob(l)).ToList();
                switch (kind)
                {
                    case Creation.Enqueue:
                        await client.EnqueueAsync(jobs[0], ct: ct);
                        break;
                    case Creation.Schedule:
                        await client.ScheduleAsync(jobs[0], TimeSpan.FromDays(1), ct: ct);
                        break;
                    case Creation.EnqueueMany:
                        await client.EnqueueManyAsync(jobs, ct: ct);
                        break;
                    case Creation.ContinueItself:
                        await client.ContinueWithAsync(ctx.JobId, jobs[0], ContinuationCondition.OnSuccess, ct: ct);
                        break;
                    case Creation.Chain:
                        await client.ChainAsync([.. jobs.Select(j => new ChainStep(j))], ct);
                        break;
                    default:
                        await client.CreateBatchAsync(
                            "children", [.. jobs.Skip(1).Select(j => new BatchJob(j))], [new BatchContinuation(jobs[0], ContinuationCondition.OnBatchCompleted)], ct);
                        break;
                }
            }
        }
    }
}
