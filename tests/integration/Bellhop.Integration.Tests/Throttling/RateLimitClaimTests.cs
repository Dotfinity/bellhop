using Bellhop.Jobs;
using Bellhop.Tests.Queues;
using Bellhop.Throttling;

namespace Bellhop.Tests.Throttling;

/// <summary>
/// Rate limits on worker nodes sharing one in-memory store: the starts of a key in a window, by the store's clock, never
/// pass the limit on any node, every start counting, and a changed limit judges the next start.
/// </summary>
public sealed class RateLimitClaimTests
{
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-109")]
    public async Task NStartsInAFixedWindow_StopEveryNodesStarts_UntilTheNextWindowOnTheStoresClock()
    {
        await using var cluster = await StartAsync();
        await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(2, _minute, RateLimitWindow.Fixed), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 7; i++)
        {
            jobs.Add(await cluster.EnqueueAsync(new RatedJob(i)));
        }

        await cluster.RunUntilAsync(() => Ended(cluster, jobs) >= 2, "two jobs ran");
        await cluster.PollAsync(3);
        Ended(cluster, jobs).Should().Be(2, "four free slots on two nodes stay free while the window is used up");

        cluster.StoreClock.Now = JobNode.Start + _minute - TimeSpan.FromMilliseconds(1);
        await cluster.PollAsync(3);
        Ended(cluster, jobs).Should().Be(2, "the window has not ended by the store's clock");

        cluster.StoreClock.Now = JobNode.Start + _minute;
        await cluster.RunUntilAsync(() => Ended(cluster, jobs) >= 4, "two more ran in the next window");
        await cluster.PollAsync(3);
        Ended(cluster, jobs).Should().Be(4);
        jobs.Where(id => cluster.Job(id).State == JobState.Enqueued).Should().AllSatisfy(id => cluster.Job(id).Attempt.Should().Be(0));
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-130")]
    public async Task ARetry_CountsAgainstTheWindowLikeAFirstStart()
    {
        await using var cluster = await StartAsync();
        await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(2, _minute, RateLimitWindow.Fixed), Ct);
        var failing = await cluster.EnqueueAsync(new RatedJob(1, Fails: true), new EnqueueOptions { RetryDelays = [TimeSpan.Zero] });
        await cluster.RunUntilAsync(() => cluster.Job(failing).Attempt == 2, "the failed job was retried");
        var other = await cluster.EnqueueAsync(new RatedJob(2));

        await cluster.PollAsync(3);
        cluster.Job(other).State.Should().Be(JobState.Enqueued, "the first attempt and the retry used up the window");
        cluster.StoreClock.Now = JobNode.Start + _minute;
        await cluster.RunUntilAsync(() => cluster.Job(other).State == JobState.Succeeded, "the other job ran in the next window");
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-109")]
    public async Task AChangedLimit_JudgesTheNextStartOnEveryNode()
    {
        await using var cluster = await StartAsync();
        await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(1, _minute, RateLimitWindow.Fixed), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 6; i++)
        {
            jobs.Add(await cluster.EnqueueAsync(new RatedJob(i)));
        }

        await cluster.RunUntilAsync(() => Ended(cluster, jobs) >= 1, "one job ran");
        await cluster.PollAsync(2);
        Ended(cluster, jobs).Should().Be(1);

        (await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(3, _minute, RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        await cluster.RunUntilAsync(() => Ended(cluster, jobs) >= 3, "two more ran under the raised limit in the same window");
        await cluster.PollAsync(3);
        Ended(cluster, jobs).Should().Be(3);

        (await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(1, _minute, RateLimitWindow.Fixed), Ct)).Should().BeTrue();
        cluster.StoreClock.Now = JobNode.Start + _minute;
        await cluster.RunUntilAsync(() => Ended(cluster, jobs) >= 4, "one ran in the next window under the lowered limit");
        await cluster.PollAsync(3);
        Ended(cluster, jobs).Should().Be(4);
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    public async Task JobsRunningWhenTheLimitChanges_AreNeitherCancelledReleasedNorRestarted()
    {
        await using var cluster = await StartAsync(released: false);
        await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(2, _minute, RateLimitWindow.Fixed), Ct);
        var noTimeout = new EnqueueOptions { Timeout = TimeSpan.FromDays(30) };
        var running = new[] { await cluster.EnqueueAsync(new RatedJob(1), noTimeout), await cluster.EnqueueAsync(new RatedJob(2), noTimeout) };
        await cluster.RunUntilAsync(() => cluster.Started.Count >= 2, "both jobs started");

        (await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(1, _minute, RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        (await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, null, Ct)).Should().BeTrue();
        await cluster.PollAsync(3);

        foreach (var id in running)
        {
            (cluster.Job(id).State, cluster.Job(id).CancellationRequested).Should().Be((JobState.Processing, false));
            cluster.Memory.History(id).Should().HaveCount(2);
        }

        cluster.ReleaseStarted();
        await cluster.RunUntilAsync(() => running.All(id => cluster.Job(id).State == JobState.Succeeded), "both jobs succeeded");
        cluster.Started.Should().HaveCount(2);
    }

    private static Task<Cluster> StartAsync(bool released = true) =>
        Cluster.StartAsync([2, 2], ["default"], released, b => b.AddGateJobs());

    private static int Ended(Cluster cluster, IEnumerable<JobId> jobs) => jobs.Count(id => cluster.Job(id).State == JobState.Succeeded);
}
