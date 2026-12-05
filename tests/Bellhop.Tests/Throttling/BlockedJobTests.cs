using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Queues;
using Bellhop.Throttling;

namespace Bellhop.Tests.Throttling;

/// <summary>A job a throttle holds back waits enqueued without penalty, and never holds back the admitted jobs behind it.</summary>
public sealed class BlockedJobTests
{
    private static readonly TimeSpan _noTimeout = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-123")]
    public async Task AJobWaitingOnItsKey_StaysEnqueuedUntouchedAsTheClocksRunOn_WhileLowerPriorityJobsRun_AndRunsAtAttemptOneOnceTheHolderEnds()
    {
        await using var cluster = await Cluster.StartAsync([3], ["default"], released: false);
        await cluster.EnqueueAsync(new WaitJob(1), new EnqueueOptions { ConcurrencyKey = "k", Priority = 9, Timeout = _noTimeout });
        await cluster.RunUntilAsync(() => cluster.Started.Count >= 1, "the holder started");
        var blocked = await cluster.EnqueueAsync(new WaitJob(2), new EnqueueOptions { ConcurrencyKey = "k", Priority = 9, MaxAttempts = 1, Timeout = _noTimeout });
        await cluster.EnqueueAsync(new WaitJob(3), new EnqueueOptions { Priority = -5, Timeout = _noTimeout });
        await cluster.EnqueueAsync(new WaitJob(4), new EnqueueOptions { Priority = -5, Timeout = _noTimeout });

        await cluster.RunUntilAsync(() => cluster.Started.Count >= 3, "the lower-priority jobs behind the blocked one started");
        cluster.Started.Order().Should().Equal(1, 3, 4);

        // An hour of polls, lease renewals, recoveries and promotions, with both clocks moving in steps the holder's
        // renewals keep up with.
        var node = cluster.Workers[0].Node;
        var step = TimeSpan.FromSeconds(5);
        var end = cluster.StoreClock.Now.AddHours(1);
        await Eventually.Async(
            () => cluster.StoreClock.Now >= end,
            "an hour passed",
            () =>
            {
                node.Clock.Advance(step);
                cluster.StoreClock.Now += step;
                (cluster.Job(blocked).State, cluster.Job(blocked).Attempt, cluster.Job(blocked).RetryAt)
                    .Should().Be((JobState.Enqueued, 0, (DateTimeOffset?)null), "the blocked job waits untouched");
            });
        cluster.Started.Order().Should().Equal([1, 3, 4], "the holder kept its claim all along");
        cluster.ReleaseStarted();
        await cluster.RunUntilAsync(() => cluster.Started.Count >= 4, "the blocked job started once the holder ended");

        var job = cluster.Job(blocked);
        (job.State, job.Attempt).Should().Be((JobState.Processing, 1), "only the claim that ended the wait counts as an attempt");
        cluster.Memory.History(blocked).Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed));
        cluster.Violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "INV-109")]
    public async Task AJobWaitingOnItsRateLimit_StaysEnqueuedUntouched_UntilTheWindowLetsItStart()
    {
        await using var cluster = await Cluster.StartAsync([2], ["default"], released: true, b => b.AddGateJobs());
        await cluster.Throttles.SetRateLimitAsync(RatedJob.Key, new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Fixed), Ct);
        var first = await cluster.EnqueueAsync(new RatedJob(1));
        await cluster.RunUntilAsync(() => cluster.Job(first).State == JobState.Succeeded, "the window's one start ran");
        var waiting = await cluster.EnqueueAsync(new RatedJob(2), new EnqueueOptions { MaxAttempts = 1, Priority = 5 });
        var plain = await cluster.EnqueueAsync(3, "default");

        await cluster.RunUntilAsync(() => cluster.Job(plain).State == JobState.Succeeded, "the admitted job behind it ran");
        for (var minutes = 10; minutes < 60; minutes += 10)
        {
            cluster.StoreClock.Now = JobNode.Start.AddMinutes(minutes);
            await cluster.PollAsync(2);
            var job = cluster.Job(waiting);
            (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.Enqueued, 0, (DateTimeOffset?)null));
        }

        cluster.StoreClock.Now = JobNode.Start.AddHours(1);
        await cluster.RunUntilAsync(() => cluster.Job(waiting).State == JobState.Succeeded, "it ran in the next window");
        cluster.Job(waiting).Attempt.Should().Be(1);
        cluster.Violations.Should().BeEmpty();
    }
}
