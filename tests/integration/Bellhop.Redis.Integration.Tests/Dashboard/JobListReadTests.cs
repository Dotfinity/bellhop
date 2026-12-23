using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// What the Redis store reads of its jobs as a whole: a page of the jobs list, filtered by state, queue, name or tag, and
/// of a secondary index, reads one page of an index set and the page's job hashes, however many jobs there are, and
/// never scans; the counts by state and of recent outcomes, which go with their jobs;
/// the queue depths; and the longest wait of a queue that is not paused.
/// </summary>
public sealed class JobListReadTests(RedisServer server) : RedisTest(server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");
    private static readonly string[] _pageOfFive = ["BYSCORE", "REV", "LIMIT", "0", "5"];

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
        lines.Where(l => l.Command == "ZRANGE").Should().OnlyContain(l => l.Arguments.Skip(4).SequenceEqual(_pageOfFive));
        lines.Count(l => l.Command == "HMGET").Should().BeLessThanOrEqualTo(15, "the first page reads its five jobs, the filtered one at most two pages of the smaller set");
    }

    [Fact]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    public async Task PagesOfEachFilterAndOfTheIndex_Over2000Jobs_ReadOnlyIndexEntriesBoundedByThePage_AndThePagesJobHashes()
    {
        const int jobs = 2_000;
        const int size = 20;
        var store = Scope.CreateStore();
        for (var chunk = 0; chunk < jobs / 500; chunk++)
        {
            await store.CreateJobsAsync(
                [.. Enumerable.Range(chunk * 500, 500).Select(i => new NewJob(i % 3 == 0 ? "OtherJob" : "PlainJob", "{}", $"q-{i % 4}", tags: [$"t-{i % 5}"]))],
                "client",
                Ct);
        }

        for (var i = 0; i < 50; i++)
        {
            (await store.ClaimJobAsync(new JobClaim("node-a", ["q-1"], ["PlainJob", "OtherJob"], _lease), Ct)).Should().NotBeNull();
        }

        var first = await PageAsync(store, new JobQuery(state: JobState.Enqueued), new JobIndexPage(size));
        var second = await PageAsync(store, new JobQuery(state: JobState.Enqueued), new JobIndexPage(size, first.Page[^1].Id));
        var reads = new[]
        {
            first,
            second,
            await PageAsync(store, new JobQuery(state: JobState.Processing), new JobIndexPage(size)),
            await PageAsync(store, new JobQuery(queue: "q-2"), new JobIndexPage(size)),
            await PageAsync(store, new JobQuery(names: ["OtherJob"]), new JobIndexPage(size)),
            await PageAsync(store, new JobQuery(tag: "t-3"), new JobIndexPage(size)),
            await PageAsync(store, new JobQuery(state: JobState.Enqueued, tag: "t-3"), new JobIndexPage(size)),
        };
        var index = await CallRecording.RecordAsync(Scope, async () =>
        {
            (await store.QueryAsync(IJobIndex.TagIndex, "t-4", new JobIndexPage(size), Ct)).Should().HaveCount(size);
            (await store.CountAsync(IJobIndex.TagIndex, "t-4", Ct)).Should().Be(jobs / 5);
        });

        reads.Should().OnlyContain(r => r.Page.Count == size, "every filter has more than a page of jobs");
        second.Page.Select(j => j.Id).Should().NotIntersectWith(first.Page.Select(j => j.Id));
        foreach (var (page, lines) in reads)
        {
            var sent = CallRecording.Sent(lines);
            sent.Select(l => l.Command).Distinct().Should().BeSubsetOf(["ZRANGE", "ZCARD", "ZSCORE", "HMGET"], "a page reads index sets and job hashes only");
            sent.Where(l => l.Command == "ZRANGE").Should().OnlyContain(l => CallRecording.Limit(l) <= size, "each read of an index is bounded by the page");
            sent.Where(l => l.Command == "HMGET").Select(l => l.Arguments[1]).Should().OnlyHaveUniqueItems().And.HaveCountLessThanOrEqualTo(2 * size);
        }

        foreach (var single in reads.Take(6))
        {
            CallRecording.Sent(single.Lines).Where(l => l.Command == "ZRANGE").Should().ContainSingle("one page of one index is one read of {0} entries, out of {1} jobs", size, jobs);
            CallRecording.Sent(single.Lines).Count(l => l.Command == "HMGET").Should().Be(size, "the page's jobs are the hashes read");
        }

        var indexSent = CallRecording.Sent(index);
        indexSent.Select(l => l.Command).Distinct().Should().BeSubsetOf(["ZRANGE", "ZRANGEBYSCORE", "ZCARD"]);
        indexSent.Where(l => l.Command is "ZRANGE" or "ZRANGEBYSCORE").Should().ContainSingle().Which.Should().Match<MonitorLine>(l => CallRecording.Limit(l) == size);
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-144")]
    public async Task APageByParent_ReadsOnlyThatJobsSetOfChildren_EveryWayAChildIsCreated_AndADeletedChildLeavesIt()
    {
        var store = Scope.CreateStore();
        await store.CreateJobsAsync([.. Enumerable.Range(0, 500).Select(_ => new NewJob("PlainJob", "{}", "default"))], "client", Ct);
        var parent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var holder = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "held"), "client", Ct)).JobId;
        var plain = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "client", Ct)).JobId;
        var bulk = (await store.CreateJobsAsync([new NewJob("PlainJob", "{}", "mail", parentId: parent), new NewJob("PlainJob", "{}", "mail")], "client", Ct))[0].JobId;
        var continuation = (await store.CreateContinuationAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
        var chain = await store.CreateChainAsync(
            [new NewJob("PlainJob", "{}", "default", parentId: parent), new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], "client", Ct);
        var member = (await store.CreateBatchAsync(new NewBatch("nightly", [new NewJob("PlainJob", "{}", "default", parentId: parent)], []), "client", Ct)).Members[0].JobId;
        var heldChain = await store.CreateChainAsync(
            [new NewJob("PlainJob", "{}", "default", uniqueKey: "held"), new NewJob("PlainJob", "{}", "default")], "client", Ct);
        await store.CreateJobsAsync([.. Enumerable.Range(0, 500).Select(_ => new NewJob("PlainJob", "{}", "default"))], "client", Ct);

        var (page, lines) = await PageAsync(store, new JobQuery(parentId: parent), new JobIndexPage(10));

        page.Select(j => j.Id).Should().Equal([member, chain[0].JobId, continuation, bulk, plain], "the children of every kind of create, newest first, and no other job");
        var sent = CallRecording.Sent(lines);
        sent.Where(l => l.Command == "ZRANGE").Should().ContainSingle("the parent's set of five holds less than a page")
            .Which.Arguments[1].Should().Be(store.Keys.Children(parent.Value).ToString());
        sent.Count(l => l.Command == "HMGET").Should().Be(5, "only the children's hashes are read, of the 1,000 jobs besides them");
        (await store.QueryJobsAsync(new JobQuery(parentId: chain[0].JobId), new JobIndexPage(10), Ct)).Select(j => j.Id)
            .Should().Equal([chain[1].JobId], "a chain step is the child of the step before it, created in the same call");
        (await store.QueryJobsAsync(new JobQuery(parentId: chain[1].JobId), new JobIndexPage(10), Ct)).Select(j => j.Id).Should().Equal([chain[2].JobId]);
        (heldChain[0].JobId, heldChain[0].Outcome).Should().Be((holder, JobCreationOutcome.Duplicate));
        (await store.QueryJobsAsync(new JobQuery(parentId: holder), new JobIndexPage(10), Ct)).Select(j => j.Id)
            .Should().Equal([heldChain[1].JobId], "a chain step whose step before is held continues the holder, a job of an earlier call");

        (await store.DeleteJobAsync(continuation, "operator", Ct)).Should().NotBeNull();
        (await Server.AdminDatabase.SortedSetScoreAsync(store.Keys.Children(parent.Value), continuation.Value)).Should().BeNull("the deleted child leaves its parent's set");
        (await store.QueryJobsAsync(new JobQuery(parentId: parent), new JobIndexPage(10), Ct)).Select(j => j.Id)
            .Should().Equal([member, chain[0].JobId, bulk, plain]);
    }

    [Fact]
    [Trait("Req", "TECH-70")]
    public async Task Counts_HoldEachStateAndTheRunsOfTheWindow_AndARemovedJobsRunsNoLongerCount()
    {
        var store = Scope.CreateStore();
        var twice = await RunAsync(store, succeed: true);
        (await store.RequeueJobAsync(twice, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var claim = (await store.ClaimJobByIdAsync(twice, "node-a", _lease, Ct)).Claimed!;
        (await store.EndRunAsync(twice, claim.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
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
        (await store.ClaimJobByIdAsync(claimed, "node-a", _lease, Ct)).Claimed.Should().NotBeNull();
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

    private async Task<(IReadOnlyList<JobSummary> Page, IReadOnlyList<AttributedLine> Lines)> PageAsync(RedisJobStore store, JobQuery query, JobIndexPage page)
    {
        IReadOnlyList<JobSummary> read = [];
        var lines = await CallRecording.RecordAsync(Scope, async () => read = await store.QueryJobsAsync(query, page, Ct));
        return (read, lines);
    }

    private static async Task<JobId> RunAsync(RedisJobStore store, bool succeed)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claim = (await store.ClaimJobByIdAsync(id, "node-a", _lease, Ct)).Claimed!;
        var ended = succeed
            ? await store.EndRunAsync(id, claim.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)
            : await store.EndRunAsync(id, claim.LeaseToken, "node-a", RunOutcome.Failed(_failure, TimeSpan.FromHours(10), JobTransitionReason.Failed), Ct);
        ended.Should().NotBeNull();
        return id;
    }
}
