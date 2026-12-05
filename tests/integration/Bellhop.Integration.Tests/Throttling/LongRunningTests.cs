using Bellhop.Jobs;
using Bellhop.Tests.Queues;

namespace Bellhop.Tests.Throttling;

/// <summary>A worker's LongRunning limit: at most that many LongRunning jobs on the node at once, its other slots free for other jobs.</summary>
public sealed class LongRunningTests
{
    // Long enough that no handler waiting for the test is abandoned however long the fake clocks run.
    private static readonly TimeSpan _noTimeout = TimeSpan.FromDays(30);

    [Fact]
    [Trait("Req", "INV-112")]
    [Trait("Req", "REQ-123")]
    public async Task ANodesLongRunningLimitBelowItsConcurrency_RunsAtMostThatMany_AndItsOtherSlotsClaimOtherJobs()
    {
        await using var cluster = await Cluster.StartAsync([4], ["default"], released: false, b => b.AddGateJobs(), longRunningLimit: 2);
        var longJobs = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            longJobs.Add(await cluster.EnqueueAsync(new LongJob(i), new EnqueueOptions { Priority = 5, Timeout = _noTimeout }));
        }

        var plain = new[]
        {
            await cluster.EnqueueAsync(new WaitJob(10), new EnqueueOptions { Timeout = _noTimeout }),
            await cluster.EnqueueAsync(new WaitJob(11), new EnqueueOptions { Timeout = _noTimeout }),
        };

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 4, "the node filled its slots");
        await cluster.PollAsync(3);
        cluster.Started.Order().Should().Equal(0, 1, 10, 11);
        longJobs.Skip(2).Should().AllSatisfy(id => (cluster.Job(id).State, cluster.Job(id).Attempt).Should().Be((JobState.Enqueued, 0)));

        cluster.Release(0);
        await cluster.RunUntilAsync(() => cluster.Started.Contains(2), "a LongRunning job started once one ended");
        await cluster.PollAsync(3);
        cluster.Started.Should().HaveCount(5);
        cluster.Violations.Should().BeEmpty();
        plain.Should().AllSatisfy(id => cluster.Job(id).State.Should().Be(JobState.Processing));
    }

    [Fact]
    [Trait("Req", "INV-112")]
    public async Task TwoNodes_AreEachJudgedOnTheirOwnLimit()
    {
        await using var cluster = await Cluster.StartAsync([3, 3], ["default"], released: false, b => b.AddGateJobs(), longRunningLimit: 1);
        for (var i = 0; i < 4; i++)
        {
            await cluster.EnqueueAsync(new LongJob(i), new EnqueueOptions { Timeout = _noTimeout });
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 2, "each node started one");
        await cluster.PollAsync(3);
        cluster.Started.Should().HaveCount(2);
        cluster.Jobs.Select(cluster.Job).Where(j => j.State == JobState.Processing).Select(j => j.LeaseOwner)
            .Should().OnlyHaveUniqueItems("each node runs its one LongRunning job");
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-112")]
    [Trait("Req", "INV-106")]
    public async Task WithoutALongRunningLimit_LongRunningJobsAreBoundOnlyByTheNodesConcurrency()
    {
        await using var cluster = await Cluster.StartAsync([3], ["default"], released: false, b => b.AddGateJobs());
        for (var i = 0; i < 5; i++)
        {
            await cluster.EnqueueAsync(new LongJob(i), new EnqueueOptions { Timeout = _noTimeout });
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 3, "the node filled its slots with LongRunning jobs");
        await cluster.PollAsync(3);
        cluster.Started.Should().HaveCount(3);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-112")]
    public async Task OverRandomClaimsAndFinishes_ANodeNeverRunsMoreLongRunningJobsThanItsLimit()
    {
        await RandomCases.ForAllAsync(3, async random =>
        {
            var limit = random.Next(1, 3);
            await using var cluster = await Cluster.StartAsync([4], ["default"], released: false, b => b.AddGateJobs(), longRunningLimit: limit);
            var jobs = new List<JobId>();
            for (var i = 0; i < 24; i++)
            {
                jobs.Add(random.Chance()
                    ? await cluster.EnqueueAsync(new LongJob(i), new EnqueueOptions { Priority = random.Next(-1, 2), Timeout = _noTimeout })
                    : await cluster.EnqueueAsync(new WaitJob(i), new EnqueueOptions { Priority = random.Next(-1, 2), Timeout = _noTimeout }));
            }

            var peak = 0;
            var node = cluster.Workers[0].Node.Id;
            await cluster.RunUntilAsync(
                () => jobs.All(id => cluster.Job(id).State == JobState.Succeeded),
                "every job ran",
                () =>
                {
                    peak = Math.Max(peak, jobs.Count(id => cluster.Job(id) is { State: JobState.Processing, IsLongRunning: true } job && job.LeaseOwner == node));
                    if (cluster.Waiting is { Count: > 0 } waiting && random.Chance())
                    {
                        cluster.Release(random.Pick(waiting));
                    }
                });

            cluster.Violations.Should().BeEmpty();
            peak.Should().BeLessThanOrEqualTo(limit);
        });
    }
}
