using Bellhop.Jobs;

namespace Bellhop.Tests.Queues;

/// <summary>A queue's concurrency limit, which holds across every node sharing the store.</summary>
public sealed class QueueLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-107")]
    [Trait("Req", "INV-106")]
    public async Task NodesClaimingAtOnce_NeverRunMoreOfALimitedQueueThanItsLimit_ForRandomLimitsAndFinishOrders()
    {
        await RandomCases.ForAllAsync(4, async random =>
        {
            var limit = random.Next(1, 4);
            var nodeLimits = Enumerable.Range(0, 3).Select(_ => random.Next(2, 5)).ToArray();
            await using var cluster = await Cluster.StartAsync(nodeLimits, ["q", "other"], released: false);
            (await cluster.Queues.SetConcurrencyLimitAsync("q", limit, Ct)).Should().BeTrue();
            var jobs = new List<JobId>();
            for (var i = 0; i < 40; i++)
            {
                jobs.Add(await cluster.EnqueueAsync(i, i % 4 == 3 ? "other" : "q", priority: random.Next(-1, 2)));
            }

            var peak = 0;
            await cluster.RunUntilAsync(
                () => jobs.All(id => cluster.Job(id).State == JobState.Succeeded),
                "every job ran",
                () =>
                {
                    peak = Math.Max(peak, jobs.Count(id => cluster.Job(id) is { State: JobState.Processing, Queue: "q" }));
                    var waiting = cluster.Waiting;
                    if (waiting.Count > 0 && random.Chance())
                    {
                        cluster.Release(random.Pick(waiting));
                    }
                });

            cluster.Violations.Should().BeEmpty();
            peak.Should().BeLessThanOrEqualTo(limit);
            nodeLimits.Sum().Should().BeGreaterThan(limit, "the nodes together could run more than the limit");
        });
    }

    [Fact]
    [Trait("Req", "INV-107")]
    [Trait("Req", "INV-110")]
    public async Task AQueueAtItsLimit_KeepsItsOtherJobsEnqueued_WhileNodesClaimFromOtherQueues_AndClaimsAgainWhenOneEnds()
    {
        // A fourth slot stays free, so only q's limit holds q2 back.
        await using var cluster = await Cluster.StartAsync([4], ["q", "other"], released: false);
        await cluster.Queues.SetConcurrencyLimitAsync("q", 1, Ct);
        var q1 = await cluster.EnqueueAsync(1, "q");
        var q2 = await cluster.EnqueueAsync(2, "q");
        var o1 = await cluster.EnqueueAsync(3, "other");
        var o2 = await cluster.EnqueueAsync(4, "other");

        await cluster.RunUntilAsync(() => cluster.Started.Count == 3, "three jobs started");
        await cluster.PollAsync(3);
        cluster.Started.Should().BeEquivalentTo([1, 3, 4]);
        cluster.Job(q2).State.Should().Be(JobState.Enqueued, "q has its limit of 1 processing");

        cluster.Release(1);
        await cluster.RunUntilAsync(() => cluster.Started.Contains(2), "q's second job started once its first ended");
        cluster.Job(q1).State.Should().Be(JobState.Succeeded);
        (cluster.Job(o1).State, cluster.Job(o2).State).Should().Be((JobState.Processing, JobState.Processing));
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-107")]
    [Trait("Req", "INV-106")]
    public async Task AQueueWithoutALimit_IsBoundOnlyByEachNodesLimit()
    {
        await using var cluster = await Cluster.StartAsync([2, 3], ["q"], released: false);
        for (var i = 0; i < 8; i++)
        {
            await cluster.EnqueueAsync(i, "q");
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count == 5, "both nodes filled their slots");
        await cluster.PollAsync(3);
        cluster.Started.Should().HaveCount(5);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-107")]
    public async Task ALimitLoweredBelowTheJobsProcessing_StopsNone_AndTheNextClaimWaitsUntilFewerAreProcessing()
    {
        await using var cluster = await Cluster.StartAsync([3], ["q"], released: false);
        var jobs = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            jobs.Add(await cluster.EnqueueAsync(i, "q"));
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count == 3, "three jobs started");
        await cluster.Queues.SetConcurrencyLimitAsync("q", 1, Ct);

        cluster.Release(0);
        cluster.Release(1);
        await cluster.RunUntilAsync(() => cluster.Job(jobs[1]).State == JobState.Succeeded, "two of the running jobs ended");
        await cluster.PollAsync(3);
        cluster.Job(jobs[3]).State.Should().Be(JobState.Enqueued, "one job is still processing, which is the new limit");
        cluster.Job(jobs[2]).State.Should().Be(JobState.Processing, "lowering the limit stops no running job");

        cluster.Release(2);
        await cluster.RunUntilAsync(() => cluster.Started.Contains(3), "the last job started once none of q's were processing");
    }
}
