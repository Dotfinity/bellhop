using Bellhop.Jobs;

namespace Bellhop.Tests.Queues;

/// <summary>
/// Pauses and maintenance racing the claims of several worker nodes. Every claim is checked against the store as it
/// stood at that claim (<see cref="Cluster"/>), so a claim that commits after a pause has committed is caught.
/// </summary>
public sealed class PauseRaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-113")]
    public async Task PausingAQueueWhileNodesClaimFromIt_LetsNoClaimFromItCommitAfterThePause()
    {
        await using var cluster = await Cluster.StartAsync([4, 4, 4], ["q", "other"], released: false);
        var q = new List<JobId>();
        var other = new List<JobId>();
        for (var i = 0; i < 300; i++)
        {
            (i % 3 == 0 ? other : q).Add(await cluster.EnqueueAsync(i, i % 3 == 0 ? "other" : "q"));
        }

        await cluster.RunUntilAsync(() => q.Count(id => cluster.Job(id).State != JobState.Enqueued) >= 20, "the nodes are claiming from q", cluster.ReleaseStarted);
        cluster.ReleaseStarted();
        (await cluster.Queues.PauseAsync("q", Ct)).Should().BeTrue();
        var claimedBeforeThePause = q.Count(id => cluster.Job(id).Attempt > 0);

        await cluster.RunUntilAsync(() => other.All(id => cluster.Job(id).State == JobState.Succeeded), "the other queue drained", cluster.ReleaseStarted);
        await cluster.PollAsync(3);
        q.Count(id => cluster.Job(id).Attempt > 0).Should().Be(claimedBeforeThePause, "no job of q was claimed after the pause");
        q.Should().Contain(id => cluster.Job(id).State == JobState.Enqueued, "the pause landed before q drained");
        cluster.Violations.Should().BeEmpty();

        await cluster.Queues.ResumeAsync("q", Ct);
        await cluster.RunUntilAsync(() => q.All(id => cluster.Job(id).State == JobState.Succeeded), "q drained once resumed", cluster.ReleaseStarted);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-114")]
    public async Task TurningMaintenanceOnWhileNodesClaim_LetsNoClaimCommitAfterIt_FromAnyQueue()
    {
        await using var cluster = await Cluster.StartAsync([4, 4, 4], ["a", "b"], released: false);
        var jobs = new List<JobId>();
        for (var i = 0; i < 300; i++)
        {
            jobs.Add(await cluster.EnqueueAsync(i, i % 2 == 0 ? "a" : "b"));
        }

        await cluster.RunUntilAsync(() => jobs.Count(id => cluster.Job(id).State != JobState.Enqueued) >= 20, "the nodes are claiming", cluster.ReleaseStarted);
        cluster.ReleaseStarted();
        (await cluster.Queues.StartMaintenanceAsync(Ct)).Should().BeTrue();
        var claimedBefore = cluster.Claims.Count;

        await cluster.RunUntilAsync(() => jobs.All(id => cluster.Job(id).State != JobState.Processing), "the jobs claimed before maintenance ended", cluster.ReleaseStarted);
        await cluster.PollAsync(3);
        cluster.Claims.Count.Should().Be(claimedBefore, "no claim commits after maintenance is on");
        jobs.Should().Contain(id => cluster.Job(id).State == JobState.Enqueued, "maintenance landed before the queues drained");
        cluster.Violations.Should().BeEmpty();

        await cluster.Queues.EndMaintenanceAsync(Ct);
        await cluster.RunUntilAsync(() => jobs.All(id => cluster.Job(id).State == JobState.Succeeded), "the queues drained once maintenance ended", cluster.ReleaseStarted);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-114")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "INV-106")]
    public async Task NoJobIsClaimedFromAPausedQueueOrDuringMaintenance_ForRandomInterleavingsOnTwoNodes()
    {
        string[] queues = ["q0", "q1", "q2"];
        await RandomCases.ForAllAsync(5, async random =>
        {
            await using var cluster = await Cluster.StartAsync(
                [random.Next(1, 4), random.Next(1, 4)], [.. queues.OrderBy(_ => random.Next())], released: false);
            var number = 0;
            for (var step = 0; step < 80; step++)
            {
                switch (random.Next(7))
                {
                    case 0 or 1:
                        await cluster.EnqueueAsync(number++, random.Pick(queues), random.Next(-1, 2));
                        break;
                    case 2:
                        await cluster.Queues.PauseAsync(random.Pick(queues), Ct);
                        break;
                    case 3:
                        await cluster.Queues.ResumeAsync(random.Pick(queues), Ct);
                        break;
                    case 4:
                        await (random.Next(3) == 0 ? cluster.Queues.StartMaintenanceAsync(Ct) : cluster.Queues.EndMaintenanceAsync(Ct));
                        break;
                    case 5:
                        if (cluster.Waiting is { Count: > 0 } waiting)
                        {
                            cluster.Release(random.Pick(waiting));
                        }

                        break;
                    default:
                        await cluster.PollAsync(1);
                        break;
                }
            }

            cluster.Violations.Should().BeEmpty();

            // Once every pause has ended, every job is eventually claimed.
            await cluster.Queues.EndMaintenanceAsync(Ct);
            foreach (var queue in queues)
            {
                await cluster.Queues.ResumeAsync(queue, Ct);
            }

            foreach (var (_, gate) in cluster.Workers)
            {
                gate.ReleaseAll();
            }

            await cluster.RunUntilAsync(() => cluster.Jobs.All(id => cluster.Job(id).State == JobState.Succeeded), "every job ran");
            cluster.Violations.Should().BeEmpty();
            cluster.Claims.Should().OnlyHaveUniqueItems().And.HaveCount(cluster.Jobs.Count);
        });
    }
}
