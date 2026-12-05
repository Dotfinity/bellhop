using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Queues;

namespace Bellhop.Tests.Throttling;

/// <summary>
/// Concurrency keys on worker nodes sharing one in-memory store: a key's Max holds across every node at each claim,
/// and a Max changed at runtime holds from the next claim without touching the jobs running.
/// </summary>
public sealed class ConcurrencyKeyTests
{
    // Long enough that no handler waiting for the test is abandoned while the fake clocks move on.
    private static readonly TimeSpan _noTimeout = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-123")]
    public async Task TwoJobsWithAMutexKey_OnTwoFreeWorkers_RunOneAfterTheOther()
    {
        await using var cluster = await Cluster.StartAsync([1, 1], ["default"], released: false);
        var j1 = await cluster.EnqueueAsync(new WaitJob(1), Keyed("tenant:7"));
        var j2 = await cluster.EnqueueAsync(new WaitJob(2), Keyed("tenant:7"));

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 1, "j1 was claimed");
        cluster.Started.Should().Equal(1);
        var first = cluster.Job(j1);
        first.State.Should().Be(JobState.Processing);

        await cluster.PollAsync(3);
        cluster.Started.Should().Equal([1], "j2's claim is impossible while j1 is processing, though a worker is free");
        (cluster.Job(j2).State, cluster.Job(j2).Attempt).Should().Be((JobState.Enqueued, 0));

        cluster.Release(1);
        await cluster.RunUntilAsync(() => cluster.Started.Count >= 2, "j2 was claimed once j1 ended");
        (cluster.Job(j1).State, cluster.Job(j2).State, cluster.Job(j2).Attempt).Should().Be((JobState.Succeeded, JobState.Processing, 1));
        cluster.Violations.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "INV-108")]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AKeyWithMaxN_HasAtMostNProcessingAcrossNodes_AndReachesN(int max)
    {
        await using var cluster = await Cluster.StartAsync([3, 3], ["default"], released: false);
        (await cluster.Throttles.SetConcurrencyKeyMaxAsync("tenant:7", max, Ct)).Should().BeTrue();
        var jobs = new List<JobId>();
        for (var i = 0; i < 8; i++)
        {
            jobs.Add(await cluster.EnqueueAsync(new WaitJob(i), Keyed("tenant:7")));
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count >= max, "the key's Max of jobs started");
        await cluster.PollAsync(3);
        cluster.Started.Should().HaveCount(max, "the nodes' other slots stay free rather than break the Max");

        await cluster.RunUntilAsync(
            () => jobs.All(id => cluster.Job(id).State == JobState.Succeeded),
            "every job ran",
            () =>
            {
                if (cluster.Waiting is { Count: > 0 } waiting)
                {
                    cluster.Release(waiting[0]);
                }
            });
        cluster.Violations.Should().BeEmpty();
        cluster.PeakHolders["tenant:7"].Should().Be(max);
    }

    [Fact]
    [Trait("Req", "INV-108")]
    public async Task AHeldKey_DoesNotHoldBackJobsWithAnotherKeyOrNone()
    {
        await using var cluster = await Cluster.StartAsync([2, 2], ["default"], released: false);
        await cluster.EnqueueAsync(new WaitJob(1), Keyed("tenant:7"));
        var held = await cluster.EnqueueAsync(new WaitJob(2), Keyed("tenant:7"));
        await cluster.EnqueueAsync(new WaitJob(3), Keyed("tenant:8"));
        await cluster.EnqueueAsync(new WaitJob(4), Keyed(null));

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 3, "every admitted job started");
        await cluster.PollAsync(3);
        cluster.Started.Order().Should().Equal(1, 3, 4);
        cluster.Job(held).State.Should().Be(JobState.Enqueued);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    public async Task AMaxLoweredBelowTwoHoldersOnTwoNodes_StopsNeither_AndAdmitsNoClaimUntilNoneHoldsTheKey()
    {
        await using var cluster = await Cluster.StartAsync([1, 1], ["default"], released: false);
        await cluster.Throttles.SetConcurrencyKeyMaxAsync("k", 2, Ct);
        await cluster.EnqueueAsync(new WaitJob(1), Keyed("k"));
        await cluster.EnqueueAsync(new WaitJob(2), Keyed("k"));
        await cluster.RunUntilAsync(() => cluster.Started.Count >= 2, "both holders started");
        var holders = cluster.Jobs.Select(cluster.Job).ToList();
        holders.Select(j => j.LeaseOwner).Should().OnlyHaveUniqueItems("one holder runs on each node");
        var waiting = await cluster.EnqueueAsync(new WaitJob(3), Keyed("k"));

        (await cluster.Throttles.SetConcurrencyKeyMaxAsync("k", 1, Ct)).Should().BeTrue();

        // Long enough for several lease renewals on each node.
        await cluster.RunUntilAsync(() => cluster.Store.RenewCalls >= 6, "the holders' leases were renewed");
        await cluster.PollAsync(3);
        foreach (var before in holders)
        {
            var now = cluster.Job(before.Id);
            (now.State, now.Attempt, now.LeaseOwner, now.CancellationRequested).Should().Be((JobState.Processing, 1, before.LeaseOwner, false));
            cluster.Memory.History(now.Id).Should().HaveCount(2, "neither holder was cancelled, released or restarted");
        }

        cluster.Job(waiting).State.Should().Be(JobState.Enqueued);
        cluster.Release(1);
        await cluster.RunUntilAsync(() => cluster.Job(holders[0].Id).State == JobState.Succeeded, "one holder ended");
        await cluster.PollAsync(3);
        cluster.Job(waiting).State.Should().Be(JobState.Enqueued, "one job still holds the key, the new Max");

        cluster.Release(2);
        await cluster.RunUntilAsync(() => cluster.Started.Contains(3), "the waiting job started once none held the key");
        cluster.Workers.Should().AllSatisfy(w => w.Node.Logged("WorkerStarted").Should().ContainSingle("no node restarted"));
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    public async Task ARaisedMax_JudgesTheNextClaimOnEveryNode_WithoutARestart()
    {
        await using var cluster = await Cluster.StartAsync([2, 2], ["default"], released: false);
        for (var i = 0; i < 5; i++)
        {
            await cluster.EnqueueAsync(new WaitJob(i), Keyed("k"));
        }

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 1, "one holder started");
        await cluster.PollAsync(2);
        cluster.Started.Should().HaveCount(1);

        (await cluster.Throttles.SetConcurrencyKeyMaxAsync("k", 3, Ct)).Should().BeTrue();
        await cluster.RunUntilAsync(() => cluster.Started.Count >= 3, "two more holders started");
        await cluster.PollAsync(3);
        cluster.Started.Should().HaveCount(3);
        cluster.Jobs.Select(cluster.Job).Where(j => j.State == JobState.Processing).Select(j => j.LeaseOwner).Distinct()
            .Should().HaveCount(2, "the nodes share the raised Max");
        cluster.Workers.Should().AllSatisfy(w => w.Node.Logged("WorkerStarted").Should().ContainSingle());
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-132")]
    public async Task ANodeCutOffWhileHoldingAKey_KeepsItHeldUntilItsLeaseEndsAndRecoveryMovesIt_ThenTheNextKeyedJobRuns()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var shared = new InMemoryJobStore(storeClock);
        var (gateA, gateB) = (new WaitGate(), new WaitGate());
        await using var a = await JobNode.StartAsync(shared, worker: true, configure: b => b.AddWaitJobs(gateA));
        try
        {
            var j1 = (await a.Client.EnqueueAsync(new WaitJob(1), Keyed("k"), Ct)).JobId;
            await a.RunUntilAsync(() => gateA.Running == 1, "node A holds the key");
            var leaseEnd = shared.Job(j1).LeaseExpiresAt!.Value;
            a.Store.CutOff(new IOException("node A is cut off"));

            await using var b = await JobNode.StartAsync(shared, worker: true, configure: c => c.AddWaitJobs(gateB));
            var j2 = (await b.Client.EnqueueAsync(new WaitJob(2), Keyed("k"), Ct)).JobId;
            storeClock.Now = leaseEnd;
            await b.RunRecoveryAsync();
            await b.RunUntilAsync(() => b.Store.ClaimsAnsweredBy(b.Id) >= 4, "node B tried to claim");
            (shared.Job(j1).State, shared.Job(j2).State).Should().Be((JobState.Processing, JobState.Enqueued), "the cut-off node's job still holds the key");

            storeClock.Now = leaseEnd + TimeSpan.FromSeconds(1);
            await b.RunUntilAsync(() => gateB.Started.Contains(2), "node B claimed the next keyed job once recovery moved the holder");
            (shared.Job(j2).State, shared.Job(j2).LeaseOwner, shared.Job(j2).Attempt).Should().Be((JobState.Processing, b.Id, 1));
            (shared.Job(j1).State, shared.Job(j1).Attempt).Should().Be((JobState.Enqueued, 1), "the recovered job now waits behind j2 for the key");
            gateB.Started.Should().Equal(2);

            gateB.Release(2);
            await b.RunUntilAsync(() => gateB.Started.Contains(1), "the recovered job ran once j2 ended");
            shared.Job(j1).Attempt.Should().Be(2);
            gateB.ReleaseAll();
        }
        finally
        {
            // Back in touch, so node A's stop is not held up by its failing store.
            a.Store.CutOff(null);
            gateA.ReleaseAll();
            gateB.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "REQ-156")]
    public async Task ManySlotsOnSeveralNodes_NeverHoldMoreThanTheMaxAtAnyClaim_WhileHandlersFinishFailTimeOutAndLoseLeases()
    {
        await RandomCases.ForAllAsync(3, async random =>
        {
            await using var cluster = await Cluster.StartAsync([3, 3, 2], ["default"], released: false);
            var max = random.Next(1, 4);
            await cluster.Throttles.SetConcurrencyKeyMaxAsync("k", max, Ct);
            var jobs = new List<JobId>();
            for (var i = 0; i < 30; i++)
            {
                var options = new EnqueueOptions
                {
                    ConcurrencyKey = i % 5 == 4 ? null : "k",
                    MaxAttempts = 3,
                    RetryDelays = [TimeSpan.Zero],
                    Timeout = random.Next(4) == 0 ? TimeSpan.FromSeconds(3) : _noTimeout,
                };
                jobs.Add(await cluster.EnqueueAsync(new WaitJob(i, Throw: random.Next(4) == 0), options));
            }

            var lease = cluster.Workers[0].Node.LeaseDuration;
            await cluster.RunUntilAsync(
                () => jobs.All(id => cluster.Job(id).State is JobState.Succeeded or JobState.DeadLettered),
                "every job ended",
                () =>
                {
                    switch (random.Next(12))
                    {
                        case < 5 when cluster.Waiting is { Count: > 0 } waiting:
                            cluster.Release(random.Pick(waiting));
                            break;
                        case 5:
                            // Every lease runs out, so the nodes recover the jobs whose handlers still run.
                            cluster.StoreClock.Now += lease + TimeSpan.FromSeconds(1);
                            break;
                        case 6:
                            cluster.Throttles.SetConcurrencyKeyMaxAsync("k", random.Chance() ? null : random.Next(1, 4), Ct).GetAwaiter().GetResult();
                            break;
                        default:
                            cluster.StoreClock.Now += TimeSpan.FromMilliseconds(random.Next(0, 500));
                            break;
                    }
                });

            cluster.Violations.Should().BeEmpty();
            jobs.Should().Contain(id => cluster.Memory.History(id).Any(t => t.Reason == JobTransitionReason.Interrupted), "some leases were lost");
            jobs.Should().Contain(id => cluster.Memory.History(id).Any(t => t.Reason == JobTransitionReason.Failed || t.Reason == JobTransitionReason.Timeout));
        });
    }

    private static EnqueueOptions Keyed(string? key) => new() { ConcurrencyKey = key, Timeout = _noTimeout };
}
