using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests;

/// <summary>
/// What the Redis store reads of its jobs as a whole: a page of the jobs list reads one page of an index set and the
/// page's job hashes, however many jobs there are; the counts by state and of recent outcomes, which go with their jobs;
/// the queue depths; and the longest wait of a queue that is not paused.
/// </summary>
public sealed class JobListReadTests(RedisServer server) : RedisTest(server)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");
    private static readonly string[] PageOfFive = ["BYSCORE", "REV", "LIMIT", "0", "5"];

    [Fact]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "TECH-54")]
    public async Task APageOfAStateFilter_ReadsOnePageOfTheIndexSet_AndThePagesJobHashes_HoweverManyJobsThereAre()
    {
        var store = Scope.CreateStore();
        await store.CreateJobsAsync([.. Enumerable.Range(0, 60).Select(i => new NewJob("PlainJob", "{}", i % 2 == 0 ? "mail" : "default"))], "client", Ct);
        var before = (await Scope.RecordedAsync()).Count;

        var page = await store.QueryJobsAsync(new JobQuery(state: JobState.Enqueued), new JobIndexPage(5), Ct);
        var tagged = await store.QueryJobsAsync(new JobQuery(state: JobState.Enqueued, queue: "mail"), new JobIndexPage(5), Ct);

        page.Should().HaveCount(5);
        tagged.Should().HaveCount(5).And.OnlyContain(j => j.Queue == "mail");
        var lines = (await Scope.RecordedAsync()).Skip(before).Where(l => !RecordingChecks.IsConnectionManagement(l)).ToList();
        lines.Select(l => l.Command).Distinct().Should().BeSubsetOf(["ZRANGE", "HMGET", "ZCARD"], "a page reads index sets and job hashes only");
        lines.Where(l => l.Command == "ZRANGE").Should().OnlyContain(l => l.Arguments.Skip(4).SequenceEqual(PageOfFive));
        lines.Count(l => l.Command == "HMGET").Should().BeLessThanOrEqualTo(15, "the first page reads its five jobs, the filtered one at most two pages of the smaller set");
    }

    [Fact]
    [Trait("Req", "TECH-70")]
    public async Task Counts_HoldEachStateAndTheRunsOfTheWindow_AndARemovedJobsRunsNoLongerCount()
    {
        var store = Scope.CreateStore();
        var twice = await RunAsync(store, succeed: true);
        (await store.RequeueJobAsync(twice, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var claim = (await store.ClaimJobByIdAsync(twice, "node-a", Lease, Ct)).Claimed!;
        (await store.MarkJobSucceededAsync(twice, claim.LeaseToken, "node-a", null, Ct)).Should().NotBeNull();
        await RunAsync(store, succeed: false);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail"), "client", Ct);

        var counts = await store.GetJobCountsAsync(TimeSpan.FromHours(1), Ct);

        (counts.Succeeded, counts.FailedAttempts).Should().Be((2L, 1L), "a job run twice counts twice");
        (counts.ByState[JobState.Succeeded], counts.ByState[JobState.Failed], counts.ByState[JobState.Enqueued]).Should().Be((1L, 1L, 1L));

        Scope.PassTime(TimeSpan.FromHours(2));
        (await store.GetJobCountsAsync(TimeSpan.FromHours(1), Ct)).Succeeded.Should().Be(0, "the runs are before the window");
        (await store.GetJobCountsAsync(TimeSpan.FromHours(3), Ct)).Succeeded.Should().Be(2);
        (await store.GetJobCountsAsync(TimeSpan.MaxValue, Ct)).Succeeded.Should().Be(2, "a window longer than any history holds all of it");

        (await store.DeleteJobAsync(twice, "operator", Ct)).Should().NotBeNull();
        var after = await store.GetJobCountsAsync(TimeSpan.FromHours(3), Ct);
        (after.Succeeded, after.FailedAttempts, after.ByState[JobState.Succeeded]).Should().Be((0L, 1L, 0L), "the deleted job's runs went with it");
    }

    [Fact]
    [Trait("Req", "TECH-70")]
    public async Task QueueDepths_CountTheEnqueuedJobsOfEachQueue_EveryPriorityAndAPausedQueueIncluded()
    {
        var store = Scope.CreateStore();
        await store.CreateJobsAsync(
            [new NewJob("PlainJob", "{}", "mail"), new NewJob("PlainJob", "{}", "mail", priority: 5), new NewJob("PlainJob", "{}", "reports")], "client", Ct);
        var claimed = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "billing"), "client", Ct)).JobId;
        (await store.ClaimJobByIdAsync(claimed, "node-a", Lease, Ct)).Claimed.Should().NotBeNull();
        (await store.SetQueuePausedAsync("reports", true, Ct)).Should().BeTrue();

        (await store.GetQueueDepthsAsync(Ct)).Should().BeEquivalentTo(new Dictionary<string, long> { ["mail"] = 2, ["reports"] = 1 });
    }

    [Fact]
    [Trait("Req", "TECH-70")]
    public async Task SchedulingLag_IsTheLongestWaitOfAQueueNotPaused_AndNoneDuringMaintenance()
    {
        var store = Scope.CreateStore();
        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.Zero, "no job waits");
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "reports"), "client", Ct);
        Scope.PassTime(TimeSpan.FromMinutes(10));
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail"), "client", Ct);
        Scope.PassTime(TimeSpan.FromMinutes(2));

        (await store.GetSchedulingLagAsync(Ct)).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(12)).And.BeLessThan(TimeSpan.FromMinutes(13));
        (await store.SetQueuePausedAsync("reports", true, Ct)).Should().BeTrue();
        (await store.GetSchedulingLagAsync(Ct)).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(2)).And.BeLessThan(TimeSpan.FromMinutes(3), "a paused queue's job does not lag");
        (await store.SetMaintenanceAsync(true, Ct)).Should().BeTrue();
        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.Zero);
    }

    private static async Task<JobId> RunAsync(RedisJobStore store, bool succeed)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claim = (await store.ClaimJobByIdAsync(id, "node-a", Lease, Ct)).Claimed!;
        var ended = succeed
            ? await store.MarkJobSucceededAsync(id, claim.LeaseToken, "node-a", null, Ct)
            : await store.MarkJobFailedAsync(id, claim.LeaseToken, "node-a", Failure, TimeSpan.FromHours(10), JobTransitionReason.Failed, null, Ct);
        ended.Should().NotBeNull();
        return id;
    }
}
