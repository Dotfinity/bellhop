using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// Retention on Redis: a finished job's keys get a whole-hash EXPIRE of its state's retention plus the store's grace, so
/// the janitor removes the job first, never a hash-field TTL; a member of an open or completed batch gets none; and the
/// janitor, RemoveExpiredJobsAsync, finds the jobs past their retention with ZRANGEBYSCORE ... LIMIT, 500 a page, removes
/// up to the count it is given (500 from the duty) and trims the index entries of those whose hashes have expired with
/// ZREM, which do not count, so a page of them never ends the call early, its parent's set of children among them; it
/// runs only on nodes with the worker.
/// </summary>
public sealed class RetentionTests(RedisServer server) : RedisTest(server)
{
    private const string _node = "node-a";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static readonly string[] _fieldTtlCommands =
        ["HEXPIRE", "HPEXPIRE", "HEXPIREAT", "HPEXPIREAT", "HTTL", "HPTTL", "HPERSIST", "HEXPIRETIME", "HPEXPIRETIME", "HGETEX", "HSETEX"];

    private IDatabase Admin => Server.AdminDatabase;

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "TECH-55")]
    public async Task EachFinishedState_GivesTheJobHashAnExpiryOfItsRetentionPlusTheGrace_AndNoHashFieldTtlIsEverSent()
    {
        var retention = new BellhopOptions
        {
            RetentionSucceeded = TimeSpan.FromHours(1),
            RetentionCancelled = TimeSpan.FromHours(2),
            RetentionDeadLettered = TimeSpan.FromHours(3),
        };
        var store = Scope.CreateStore(bellhop: retention);
        var before = (await Scope.AllRecordedAsync()).Count;
        var succeeded = await ClaimNewAsync(store);
        (await store.EndRunAsync(succeeded.Id, succeeded.Token, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var deadLettered = await ClaimNewAsync(store);
        (await store.EndRunAsync(deadLettered.Id, deadLettered.Token, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        var cancelled = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        (await store.CancelJobAsync(cancelled, "operator", Ct))!.Job.State.Should().Be(JobState.Cancelled);

        await ShouldExpireInAsync(store, succeeded.Id, retention.RetentionSucceeded);
        await ShouldExpireInAsync(store, deadLettered.Id, retention.RetentionDeadLettered);
        await ShouldExpireInAsync(store, cancelled, retention.RetentionCancelled);
        (await Scope.AllRecordedAsync()).Skip(before)
            .Where(l => l.Name?.StartsWith(Scope.Stem + "-", StringComparison.Ordinal) == true)
            .Select(l => l.Line.Command).Should().NotContain(_fieldTtlCommands);
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-145")]
    public async Task AMemberThatFinishesWhileItsBatchIsOpenOrCompleted_GetsNoExpiry_AndTheJanitorPassesItOver()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromHours(1), RetentionDeadLettered = TimeSpan.FromHours(1) });
        var batch = await store.CreateBatchAsync(
            new NewBatch("nightly", [new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], []), "client", Ct);
        var (first, second) = (batch.Members[0].JobId, batch.Members[1].JobId);

        var firstClaim = (await store.ClaimJobByIdAsync(first, _node, _lease, Ct)).Claimed!;
        (await store.EndRunAsync(first, firstClaim.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(BatchState.Open);
        (await Admin.KeyTimeToLiveAsync(store.Keys.Job(first))).Should().BeNull("a member of an open batch is kept for the batch");

        var secondClaim = (await store.ClaimJobByIdAsync(second, _node, _lease, Ct)).Claimed!;
        (await store.EndRunAsync(second, secondClaim.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        (await store.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(BatchState.Completed);
        (await Admin.KeyTimeToLiveAsync(store.Keys.Job(second))).Should().BeNull("a member of a completed batch is kept for the batch");

        Scope.PassTime(TimeSpan.FromHours(2));
        (await store.RemoveExpiredJobsAsync(TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 500, _node, Ct)).Jobs.Should().BeEmpty();
        (await store.GetJobAsync(first, Ct)).Should().NotBeNull();
        (await store.GetJobAsync(second, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-514")]
    public async Task IndexEntriesOfJobsWhoseHashesExpired_AreTrimmedByTheJanitor_500APage_WithoutEndingTheCall()
    {
        const int jobs = 510;
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromSeconds(1) });
        var ids = await SucceedAsync(store, jobs);
        await ExpireAsync(store, ids);
        await ShouldBeListedAsync(store, jobs);

        var pass = await JanitorPassAsync(store, 500);

        pass.Removal.Jobs.Should().BeEmpty("a job whose hash expired can no longer be read, so it is not returned");
        pass.Read.Should().Equal([500, 500], "the trims do not count against the call's count, so it reads the next page");
        await ShouldBeListedAsync(store, 0);
        (await Scope.KeysAsync()).Where(k => k.Contains(":job:", StringComparison.Ordinal)).Should().BeEmpty("nothing of the expired jobs is left");
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-514")]
    public async Task JobsBehindAPageOfJobsWhoseHashesExpired_AreRemovedAndReturnedByTheSameCall_SoAShortReturnMeansNoMore()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromSeconds(1) });
        await ExpireAsync(store, await SucceedAsync(store, 510));
        var live = await SucceedAsync(store, 5);
        Scope.PassTime(TimeSpan.FromSeconds(2));

        var pass = await JanitorPassAsync(store, 500);

        pass.Removal.Jobs.Select(j => j.Id).Should().BeEquivalentTo(live, "the jobs after the trimmed page are past their retention too");
        await ShouldBeListedAsync(store, 0);
        var next = await JanitorPassAsync(store, 500, trims: false);
        next.Removal.Jobs.Should().BeEmpty("the first call returned fewer than its count because no more had expired");
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    public async Task AJanitorPassGivenACount_RemovesThatMany()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromSeconds(1) });
        var ids = await SucceedAsync(store, 12);
        Scope.PassTime(TimeSpan.FromSeconds(2));

        var pass = await JanitorPassAsync(store, 7);

        pass.Removal.Jobs.Select(j => j.Id).Should().Equal(ids.Take(7), "the call removes the jobs that finished first, up to its count");
        await ShouldBeListedAsync(store, 5);
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-145")]
    public async Task FinishedBatchesWithinTheShortestRetention_AreNotRead_NorAreAnyOfTheirMembers()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromHours(1) });
        for (var b = 0; b < 3; b++)
        {
            await SucceedAsync(store, await CreateBatchAsync(store));
        }

        IReadOnlyList<BatchRemoval>? removals = null;
        var hour = TimeSpan.FromHours(1);
        var lines = await CallRecording.RecordAsync(Scope, async () => removals = await store.RemoveExpiredBatchesAsync(hour, hour, hour, 500, _node, Ct));

        removals.Should().BeEmpty();
        var sent = CallRecording.Sent(lines);
        sent.Where(l => l.Arguments.Count > 1 && l.Arguments[1].Contains(":batch:", StringComparison.Ordinal)).Should().BeEmpty("no batch that finished within the retention is read");
        sent.Where(l => l.Arguments.Count > 1 && l.Arguments[1].Contains(":job:", StringComparison.Ordinal)).Should().BeEmpty("nor any of its members");
        sent.Should().ContainSingle(l => l.Command == "ZRANGEBYSCORE" && l.Arguments[1] == store.Keys.FinishedBatches.ToString(), "the finished batches are read by when they finished");
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-145")]
    public async Task ABatchWithAMemberStillWithinItsRetention_IsKept_WithoutReadingAnyMembersEntries_WhileAnExpiredOneIsRemoved()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromHours(1) });
        var expired = await CreateBatchAsync(store);
        var kept = await CreateBatchAsync(store);
        await SucceedAsync(store, expired.Members.Select(m => m.JobId!).ToList());
        await SucceedAsync(store, kept.Members.Select(m => m.JobId!).ToList());
        Scope.PassTime(TimeSpan.FromHours(2));
        var again = kept.Members[1].JobId!;
        (await store.RequeueJobAsync(again, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        await SucceedAsync(store, [again]);

        IReadOnlyList<BatchRemoval>? removals = null;
        var hour = TimeSpan.FromHours(1);
        var lines = await CallRecording.RecordAsync(Scope, async () => removals = await store.RemoveExpiredBatchesAsync(hour, hour, hour, 500, _node, Ct));

        removals!.Select(r => r.Batch.Id).Should().Equal([expired.BatchId], "the other batch has a member that succeeded again an hour ago");
        (await store.GetBatchAsync(kept.BatchId!, Ct)).Should().NotBeNull();
        CallRecording.Sent(lines).Where(l => l.Command == "SMEMBERS").Select(l => l.Arguments[1])
            .Should().BeEquivalentTo(expired.Members.Select(m => store.Keys.Entries(m.JobId!.Value).ToString()), "only the batch removed has its members' entries read");
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-145")]
    public async Task ABatchWhoseLastFinishedMemberWasDeleted_IsRemovedOnceTheOtherMembersRetentionHasPassed()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromHours(1) });
        var batch = await CreateBatchAsync(store);
        await SucceedAsync(store, [batch.Members[0].JobId]);
        Scope.PassTime(TimeSpan.FromHours(2));
        await SucceedAsync(store, [batch.Members[1].JobId]);
        (await store.DeleteJobAsync(batch.Members[1].JobId, "operator", Ct)).Should().NotBeNull();

        var hour = TimeSpan.FromHours(1);
        var removals = await store.RemoveExpiredBatchesAsync(hour, hour, hour, 500, _node, Ct);

        removals.Select(r => r.Batch.Id).Should().Equal([batch.BatchId], "the member left succeeded two hours ago, though the batch finished just now");
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-56")]
    public async Task AJanitorPass_TakesOutOfTheNamespacesTagsEachTagItsRemovalsAndTrimsLeaveWithoutJobs_AndKeepsTheRestWithTheirScores()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromSeconds(1) });
        var expired = await SucceedTaggedAsync(store, "trimmed", "shared", "odd:{tag}%");
        var removed = await SucceedTaggedAsync(store, "removed", "shared");
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: ["shared", "kept"]), "client", Ct);
        await TagRegistry.ShouldHoldAsync(Admin, store.Keys, ("trimmed", 1), ("shared", 2), ("odd:{tag}%", 3), ("removed", 4), ("kept", 5));
        await ExpireAsync(store, [expired]);

        var pass = await JanitorPassAsync(store, 500);

        pass.Removal.Jobs.Select(j => j.Id).Should().Equal([removed], "the job whose hash is left is removed, the other's entries trimmed");
        await TagRegistry.ShouldHoldAsync(Admin, store.Keys, ("shared", 2), ("kept", 5));
        (await store.GetTagSummariesAsync(new TagSummaryPage(10), Ct)).Tags.Select(t => (t.Tag, t.Jobs)).Should().Equal([("shared", 1L), ("kept", 1L)]);
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-56")]
    public async Task ABatchsRemoval_TakesOutOfTheNamespacesTagsEachTagItsMembersLeaveWithoutJobs()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromHours(1) });
        var batch = await store.CreateBatchAsync(
            new NewBatch(
                "nightly",
                [new NewJob("PlainJob", "{}", "default", tags: ["batch-only", "shared"]), new NewJob("PlainJob", "{}", "default", tags: ["batch:{only}"])],
                []),
            "client",
            Ct);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: ["shared"]), "client", Ct);
        await SucceedAsync(store, batch);
        Scope.PassTime(TimeSpan.FromHours(2));

        var hour = TimeSpan.FromHours(1);
        (await store.RemoveExpiredBatchesAsync(hour, hour, hour, 500, _node, Ct)).Select(r => r.Batch.Id).Should().Equal([batch.BatchId]);

        await TagRegistry.ShouldHoldAsync(Admin, store.Keys, ("shared", 2));
        (await store.GetTagSummariesAsync(new TagSummaryPage(10), Ct)).Tags.Select(t => (t.Tag, t.Jobs)).Should().Equal([("shared", 1L)]);
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-514")]
    public async Task AJanitorPass_TakesTheChildrenItRemovesAndTrimsOutOfTheirParentsSet_AndKeepsTheChildrenStillStored()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromSeconds(1) });
        var parent = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var removed = await SucceedChildAsync(store, parent);
        var trimmed = await SucceedChildAsync(store, parent);
        var kept = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "client", Ct)).JobId;
        (await store.QueryJobsAsync(new JobQuery(parentId: parent), new JobIndexPage(10), Ct)).Select(j => j.Id).Should().Equal([kept, trimmed, removed]);
        await ExpireAsync(store, [trimmed]);

        var pass = await JanitorPassAsync(store, 500);

        pass.Removal.Jobs.Select(j => j.Id).Should().Equal([removed], "the child whose hash is left is removed, the other's entries trimmed");
        (await Admin.SortedSetRangeByRankAsync(store.Keys.Children(parent.Value))).Select(m => m.ToString()).Should().Equal([kept.Value], "only the child still stored is listed");
        (await store.QueryJobsAsync(new JobQuery(parentId: parent), new JobIndexPage(10), Ct)).Select(j => j.Id).Should().Equal([kept]);
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-145")]
    public async Task AJanitorPassThatRemovesAParentAndItsChildren_LeavesNoSetOfChildren_WhicheverGoesFirst()
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = TimeSpan.FromSeconds(1) });
        var first = await SucceedAsync(store, 1);
        var parent = first[0];
        var children = new List<JobId> { await SucceedChildAsync(store, parent), await SucceedChildAsync(store, parent) };
        var grandchild = await SucceedChildAsync(store, children[0]);
        Scope.PassTime(TimeSpan.FromSeconds(2));

        var removedFirst = await JanitorPassAsync(store, 1, trims: false);
        removedFirst.Removal.Jobs.Select(j => j.Id).Should().Equal([parent], "the parent finished first, so it goes first");
        (await store.QueryJobsAsync(new JobQuery(parentId: parent), new JobIndexPage(10), Ct)).Select(j => j.Id)
            .Should().Equal([children[1], children[0]], "the children of a removed parent are still stored, so a query by its id lists them");
        var rest = await JanitorPassAsync(store, 500, trims: false);

        rest.Removal.Jobs.Select(j => j.Id).Should().BeEquivalentTo([.. children, grandchild]);
        foreach (var id in new[] { parent, children[0], children[1], grandchild })
        {
            (await Admin.KeyExistsAsync(store.Keys.Children(id.Value))).Should().BeFalse("no set of children outlives the children of {0}", id);
        }

        (await Scope.KeysAsync()).Where(k => k.EndsWith(":children", StringComparison.Ordinal)).Should().BeEmpty("retention leaves no set of children behind");
    }

    [Fact]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "REQ-40")]
    public async Task ANodeWithoutTheWorker_RunsNoJanitorPass_WhileAWorkerNodeRunsOneOf500()
    {
        var clientConnection = Scope.ConnectionString();
        var workerConnection = Scope.ConnectionString();
        await using var client = RedisHost.Create(b => b.UseRedis(clientConnection, o => o.KeyPrefix = Scope.Prefix).AddClient());
        await using var worker = RedisHost.Create(b => b.UseRedis(workerConnection, o => o.KeyPrefix = Scope.Prefix).AddWorker());
        await client.StartAsync();
        await worker.StartAsync();

        await Polling.UntilAsync(async () => (await JanitorReadsAsync(Name(workerConnection))).Count > 0, "the worker node ran a janitor pass");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        (await JanitorReadsAsync(Name(workerConnection))).Should().Contain(l => CallRecording.Limit(l) == 500, "a pass reads up to 500 jobs of a finished state");
        (await JanitorReadsAsync(Name(clientConnection))).Should().BeEmpty("a node without the worker runs no janitor");
    }

    private async Task<IReadOnlyList<MonitorLine>> JanitorReadsAsync(string client) =>
        [.. (await Scope.AllRecordedAsync())
            .Where(l => l.Name == client && !l.Line.IsLua && l.Line.Command == "ZRANGEBYSCORE" && l.Line.Arguments[1].Contains(":finished:", StringComparison.Ordinal))
            .Select(l => l.Line)];

    private static string Name(string connectionString) =>
        connectionString.Split(',').Single(p => p.StartsWith("name=", StringComparison.Ordinal))["name=".Length..];

    /// <summary>
    /// Runs one janitor pass; returns what it removed and the LIMIT counts of its reads of the finished set of succeeded
    /// jobs. Unless <paramref name="trims"/> is false, the pass must have removed index entries with ZREM.
    /// </summary>
    private async Task<(JobRemoval Removal, IReadOnlyList<long> Read)> JanitorPassAsync(RedisJobStore store, int maxCount, bool trims = true)
    {
        JobRemoval? removal = null;
        var retention = TimeSpan.FromSeconds(1);
        var lines = await CallRecording.RecordAsync(Scope, async () => removal = await store.RemoveExpiredJobsAsync(retention, retention, retention, maxCount, _node, Ct));
        var sent = CallRecording.Sent(lines);
        sent.Select(l => l.Command).Should().NotContain(["KEYS", "SCAN", "SSCAN", "HSCAN", "ZSCAN"]);
        if (trims)
        {
            lines.Where(l => l.Line.IsLua && l.Line.Command == "ZREM").Should().NotBeEmpty("the script trims the index entries with ZREM");
        }

        return (removal!, [.. sent.Where(l => l.Command == "ZRANGEBYSCORE" && l.Arguments[1] == store.Keys.Finished(JobState.Succeeded).ToString()).Select(CallRecording.Limit)]);
    }

    private static Task<BatchCreation> CreateBatchAsync(RedisJobStore store) =>
        store.CreateBatchAsync(new NewBatch("nightly", [new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], []), "client", Ct);

    private static Task SucceedAsync(RedisJobStore store, BatchCreation batch) => SucceedAsync(store, batch.Members.Select(m => m.JobId!).ToList());

    private static async Task SucceedAsync(RedisJobStore store, IReadOnlyList<JobId> ids)
    {
        foreach (var id in ids)
        {
            var claim = (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
            (await store.EndRunAsync(id, claim.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }
    }

    private static async Task<JobId> SucceedTaggedAsync(RedisJobStore store, params string[] tags)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: tags), "client", Ct)).JobId;
        await SucceedAsync(store, [id]);
        return id;
    }

    private static async Task<JobId> SucceedChildAsync(RedisJobStore store, JobId parent)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), "client", Ct)).JobId;
        await SucceedAsync(store, [id]);
        return id;
    }

    private static async Task<List<JobId>> SucceedAsync(RedisJobStore store, int count)
    {
        var ids = new List<JobId>();
        for (var start = 0; start < count; start += 500)
        {
            var created = await store.CreateJobsAsync([.. Enumerable.Range(0, Math.Min(500, count - start)).Select(_ => new NewJob("PlainJob", "{}", "default"))], "client", Ct);
            ids.AddRange(created.Select(c => c.JobId));
        }

        foreach (var id in ids)
        {
            var claim = (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
            (await store.EndRunAsync(id, claim.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }

        return ids;
    }

    /// <summary>
    /// Passes the jobs' retention and removes the keys their expiry removes, as the server does once the grace has passed
    /// too: the expiry runs on the server's own clock, which a test cannot move.
    /// </summary>
    private async Task ExpireAsync(RedisJobStore store, IReadOnlyList<JobId> ids)
    {
        Scope.PassTime(TimeSpan.FromSeconds(2));
        foreach (var id in ids)
        {
            (await Admin.KeyTimeToLiveAsync(store.Keys.Job(id))).Should().NotBeNull("the finished job's hash expires");
            await Admin.KeyDeleteAsync([store.Keys.Job(id.Value), store.Keys.History(id.Value), store.Keys.Log(id.Value), store.Keys.Result(id.Value)]);
        }
    }

    /// <summary>How many jobs the finished set and the indexes of the state, queue, name and namespace still list.</summary>
    private async Task ShouldBeListedAsync(RedisJobStore store, long count)
    {
        RedisKey[] sets =
        [
            store.Keys.Finished(JobState.Succeeded), store.Keys.State(JobState.Succeeded), store.Keys.Namespace(RedisKeys.QueueJobsEntry("default")),
            store.Keys.Namespace(RedisKeys.NameJobsEntry("PlainJob")), store.Keys.AllJobs, store.Keys.SucceededRuns,
        ];
        foreach (var set in sets)
        {
            (await Admin.SortedSetLengthAsync(set)).Should().Be(count, $"{set} lists the jobs not trimmed yet");
        }
    }

    private async Task ShouldExpireInAsync(RedisJobStore store, JobId id, TimeSpan retention)
    {
        var ttl = await Admin.KeyTimeToLiveAsync(store.Keys.Job(id));
        ttl.Should().NotBeNull().And.BeCloseTo(
            retention + RedisJobStore.ExpiryGrace, TimeSpan.FromSeconds(30), $"the hash of a job finished as {(await store.GetJobAsync(id, Ct))!.State} expires after that state's retention and the grace");
    }

    private static async Task<(JobId Id, string Token)> ClaimNewAsync(RedisJobStore store)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        return (id, (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!.LeaseToken);
    }
}
