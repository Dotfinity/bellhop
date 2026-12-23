using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Queues;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A worker with queue weights claims from its queues by weighted round-robin; one without claims in strict order.
/// Within a queue, the store's order and the throttles hold either way.
/// </summary>
public sealed class WeightedQueueTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<string, int> _weights = new(StringComparer.Ordinal) { ["a"] = 3, ["b"] = 2, ["c"] = 1 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-159")]
    public async Task AWeightedWorker_ClaimsEachQueueInProportionToItsWeight_FromLaterQueuesWhileEarlierOnesHaveJobs()
    {
        await using var cluster = await Cluster.StartAsync([], ["a", "b", "c"]);
        var queues = await EnqueueAsync(cluster, ("a", 40), ("b", 40), ("c", 40));
        await cluster.AddWorkerAsync(1, ["a", "b", "c"], worker: o => o.QueueWeights = _weights);

        await cluster.RunUntilAsync(() => cluster.Claims.Count >= 60, "60 jobs were claimed");

        var claimed = cluster.Claims.Take(60).Select(id => queues[id]).ToList();
        claimed.Chunk(6).Should().AllSatisfy(run => run.GroupBy(q => q).ToDictionary(g => g.Key, g => g.Count())
            .Should().BeEquivalentTo(_weights, "while every queue has jobs, each run of 6 claims gives each queue its weight"));
        claimed.IndexOf("c").Should().BeLessThan(6, "c is claimed from while a still has jobs, as strict order would not");
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    [Trait("Req", "INV-113")]
    public async Task APausedQueue_GivesItsTurnsToTheOthersByWeight_AndClaimsNoBurstOnceResumed()
    {
        await using var cluster = await Cluster.StartAsync([], ["a", "b", "c"]);
        await cluster.Queues.PauseAsync("b", Ct);
        var queues = await EnqueueAsync(cluster, ("a", 60), ("b", 60), ("c", 60));
        await cluster.AddWorkerAsync(
            1, ["a", "b", "c"], released: false, worker: o => o.QueueWeights = new Dictionary<string, int> { ["a"] = 2, ["b"] = 1, ["c"] = 1 });

        var paused = await ClaimOneByOneAsync(cluster, queues, first: 1, count: 60);
        paused.Should().NotContain("b");
        paused.Count(q => q == "a").Should().BeCloseTo(40, 2, "a and c share b's turns 2 to 1");

        // The worker's one slot holds the last job claimed, so nothing is claimed until the test lets it.
        await cluster.Queues.ResumeAsync("b", Ct);
        var resumed = await ClaimOneByOneAsync(cluster, queues, first: 61, count: 40);
        resumed.Take(4).Count(q => q == "b").Should().BeLessThanOrEqualTo(2, "b built no credit while it was paused");
        resumed.Count(q => q == "b").Should().BeCloseTo(10, 2);
        resumed.Count(q => q == "a").Should().BeCloseTo(20, 2);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-110")]
    [Trait("Req", "REQ-159")]
    public async Task AWorkerWithoutWeights_ClaimsInStrictQueueOrder()
    {
        await using var cluster = await Cluster.StartAsync([], ["a", "b", "c"]);
        var queues = await EnqueueAsync(cluster, ("c", 5), ("b", 5), ("a", 5));
        await cluster.AddWorkerAsync(1, ["a", "b", "c"]);

        await cluster.RunUntilAsync(() => cluster.Claims.Count == 15, "every job was claimed");

        cluster.Claims.Select(id => queues[id]).Should().Equal(
            Enumerable.Repeat("a", 5).Concat(Enumerable.Repeat("b", 5)).Concat(Enumerable.Repeat("c", 5)));
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public async Task OverThousandsOfClaimsFromQueuesThatAlwaysHaveJobs_TheSharesAreTheWeightsExactly()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        IJobStore jobs = store;
        var weights = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 5, ["b"] = 3, ["c"] = 1, ["d"] = 1 };
        var order = new WeightedQueueOrder([.. weights.Keys], weights);
        var claim = new JobClaim("node", [.. weights.Keys], ["PlainJob"], _lease);
        foreach (var queue in weights.Keys)
        {
            for (var i = 0; i < 2; i++)
            {
                await jobs.CreateJobAsync(new NewJob("PlainJob", "{}", queue), "client", Ct);
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var turn = 1; turn <= 5_000; turn++)
        {
            var claimed = (await jobs.ClaimJobAsync(claim.InQueueOrder(order.Next()), Ct))!;
            order.Claimed(claimed.Job.Queue);
            counts[claimed.Job.Queue] = counts.GetValueOrDefault(claimed.Job.Queue) + 1;
            (await jobs.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, "node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

            // Each queue gets a new job for every one claimed, so it always has one.
            await jobs.CreateJobAsync(new NewJob("PlainJob", "{}", claimed.Job.Queue), "client", Ct);
            if (turn % 10 == 0)
            {
                counts.Should().BeEquivalentTo(weights.ToDictionary(w => w.Key, w => w.Value * turn / 10), $"after {turn} claims");
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-156")]
    public async Task WithinAWeightedQueue_PriorityThenEnqueueOrderHolds_AndABlockedJobIsSkipped()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var weights = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 1 };
        var order = new WeightedQueueOrder(["a", "b"], weights);
        var claim = new JobClaim("node", ["a", "b"], ["PlainJob"], _lease);
        async Task<JobId> CreateAsync(string queue, int priority, string? key = null) =>
            (await store.CreateJobAsync(new NewJob("PlainJob", "{}", queue, priority, concurrencyKey: key), "client", Ct)).JobId;

        var holder = await CreateAsync("a", 9, "k");
        var blocked = await CreateAsync("a", 9, "k");
        var a1 = await CreateAsync("a", 1);
        var a2 = await CreateAsync("a", 1);
        var a3 = await CreateAsync("a", 5);
        var b1 = await CreateAsync("b", 0);
        var b2 = await CreateAsync("b", 3);

        var claimed = new List<JobId>();
        while (await store.ClaimJobAsync(claim.InQueueOrder(order.Next()), Ct) is { } next)
        {
            order.Claimed(next.Job.Queue);
            claimed.Add(next.Job.Id);
        }

        claimed.Should().Equal(holder, b2, a3, b1, a1, a2);
        store.Job(blocked).State.Should().Be(JobState.Enqueued);
    }

    // Lets a worker of concurrency 1 whose jobs wait for the test make its claims first to first + count - 1 one at a
    // time: each job is released only once the claim after it is wanted, and the last stays running. The claim numbers
    // are given, not read from the claims so far: the worker makes its first claim as soon as it starts, so a count read
    // then may or may not include it, and its job may not have started yet.
    private static async Task<List<string>> ClaimOneByOneAsync(Cluster cluster, Dictionary<JobId, string> queues, int first, int count)
    {
        for (var claim = first; claim < first + count; claim++)
        {
            if (claim > 1)
            {
                // The job of the claim before, which the last wait saw started.
                cluster.Release(cluster.Waiting.Single());
            }

            var made = claim;
            await cluster.RunUntilAsync(() => cluster.Claims.Count == made && cluster.Waiting.Count == 1, $"claim {made} was made and its job started");
        }

        return [.. cluster.Claims.Skip(first - 1).Take(count).Select(id => queues[id])];
    }

    private static async Task<Dictionary<JobId, string>> EnqueueAsync(Cluster cluster, params (string Queue, int Count)[] jobs)
    {
        var queues = new Dictionary<JobId, string>();
        var number = 0;
        foreach (var (queue, count) in jobs)
        {
            for (var i = 0; i < count; i++)
            {
                var options = new EnqueueOptions { Queue = queue, Timeout = TimeSpan.FromDays(30) };
                queues[await cluster.EnqueueAsync(new WaitJob(number++), options)] = queue;
            }
        }

        return queues;
    }
}
