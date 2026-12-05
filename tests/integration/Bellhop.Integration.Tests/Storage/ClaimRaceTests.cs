using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>Several workers racing for the same jobs: each job is claimed by one of them, once.</summary>
public sealed class ClaimRaceTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-104")]
    [Trait("Req", "INV-103")]
    public async Task SecondWorker_CannotClaimAJobAnotherWorkerClaimed()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var j = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var a = await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct);
        var b = await store.ClaimJobAsync(new JobClaim("node-b", ["default"], ["PlainJob"], _lease), Ct);

        a!.Job.Id.Should().Be(j);
        b.Should().BeNull("the job's only claim belongs to node A");
        store.Job(j).LeaseOwner.Should().Be("node-a");
        store.History(j).Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-103")]
    public async Task ConcurrentClaims_OnOneStore_ClaimEachJobExactlyOnce()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var jobs = new HashSet<JobId>();
        for (var i = 0; i < 2_000; i++)
        {
            jobs.Add((await store.CreateJobAsync(new NewJob(i % 3 == 0 ? "other" : "PlainJob", "{}", i % 2 == 0 ? "a" : "b"), "client", Ct)).JobId);
        }

        var claimed = new ConcurrentQueue<(string Node, ClaimedJob Job)>();
        using var start = new Barrier(16);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(worker => Task.Run(
            async () =>
            {
                var claim = new JobClaim($"node-{worker}", worker % 2 == 0 ? ["a", "b"] : ["b", "a"], ["PlainJob", "other"], _lease);
                start.SignalAndWait(Ct);
                while (await store.ClaimJobAsync(claim, Ct) is { } job)
                {
                    claimed.Enqueue((claim.Node, job));
                }
            },
            Ct)));

        var ids = claimed.Select(c => c.Job.Job.Id.Value).ToList();
        ids.Distinct(StringComparer.Ordinal).Count().Should().Be(ids.Count, "no job is claimed twice");
        ids.ToHashSet(StringComparer.Ordinal).SetEquals(jobs.Select(id => id.Value)).Should().BeTrue("every job is claimed");
        claimed.Select(c => c.Job.LeaseToken).Distinct(StringComparer.Ordinal).Count().Should().Be(ids.Count, "every claim has its own token");
        foreach (var (node, job) in claimed)
        {
            var stored = store.Job(job.Job.Id);
            (stored.State, stored.LeaseOwner).Should().Be((JobState.Processing, node));
        }
    }

    [Fact]
    [Trait("Req", "INV-103")]
    [Trait("Req", "SCN-104")]
    public async Task WorkerNodesRacingForTheSameJobs_NeverClaimOneTwice_ForRandomStartOrdersAndHandlerDurations()
    {
        await RandomCases.ForAllAsync(5, async random =>
        {
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var nodes = new List<(JobNode Node, WaitGate Gate)>();
            var claims = new ConcurrentQueue<(string Node, JobId Job)>();
            var ids = new List<JobId>();
            try
            {
                var nodeCount = random.Next(2, 5);
                var clientGate = new WaitGate();
                var client = await JobNode.StartAsync(store, configure: b => b.AddWaitJobs(clientGate));
                nodes.Add((client, clientGate));
                // The workers' clocks move on by many minutes while the handlers wait for the test, so the jobs get the
                // longest timeout: one that timed out would be retried, and the frozen store clock never brings its retry due.
                var noTimeout = new EnqueueOptions { Timeout = TimeSpan.FromDays(30) };
                for (var i = 0; i < 60; i++)
                {
                    ids.Add((await client.Client.EnqueueAsync(new WaitJob(i), noTimeout, Ct)).JobId);
                }

                // The workers start one after another in a random order of limits, so the early ones race the late ones.
                foreach (var limit in Enumerable.Range(0, nodeCount).Select(_ => random.Next(2, 6)).OrderBy(_ => random.Next()))
                {
                    var gate = new WaitGate();
                    var observed = new ObservedStore(store);
                    var node = JobNode.Create(observed, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = limit));
                    observed.OnClaim = claimed =>
                    {
                        if (claimed is not null)
                        {
                            claims.Enqueue((node.Id, claimed.Job.Id));
                        }
                    };
                    nodes.Add((node, gate));
                    await node.Host.StartAsync(Ct);
                }

                var workers = nodes.Skip(1).ToList();
                await Eventually.Async(
                    () => ids.All(id => store.Job(id).State == JobState.Succeeded),
                    "every job succeeded",
                    () =>
                    {
                        foreach (var (node, gate) in workers)
                        {
                            node.Clock.Advance(node.PollInterval);
                            var running = gate.Started.ToList();
                            if (running.Count > 0 && random.Chance())
                            {
                                gate.Release(random.Pick(running));
                            }
                        }
                    });

                claims.Select(c => c.Job).Should().OnlyHaveUniqueItems("no job was claimed by two workers, or twice by one");
                claims.Should().HaveCount(ids.Count);
                workers.SelectMany(w => w.Gate.Started).Should().OnlyHaveUniqueItems("each job ran once").And.HaveCount(ids.Count);
                foreach (var (node, job) in claims)
                {
                    store.History(job).Where(t => t.Reason == JobTransitionReason.Claimed).Select(t => t.Node).Should().Equal(node);
                }
            }
            finally
            {
                foreach (var (node, gate) in nodes)
                {
                    gate.ReleaseAll();
                    await node.DisposeAsync();
                }
            }
        });
    }
}
