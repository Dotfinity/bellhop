using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The Redis claim and its lease: a claim moves the job from its queue's ready list to the claiming node's working list
/// and puts it in the lease set scored by its deadline, the claim's server time plus the lease; a renewal moves that
/// score; recovery takes only deadlines past by the server's clock; and claimers on several stores at once never put a
/// job in two working lists or hold it twice.
/// </summary>
public sealed class ClaimLeaseTests(RedisServer server) : RedisTest(server)
{
    private const string _node = "node-a";

    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(90);

    [Fact]
    [Trait("Req", "TECH-62")]
    public async Task AClaim_MovesTheJobFromTheReadyList_ToTheNodesWorkingList_AndIntoTheLeaseSetAtTheClaimsServerTimePlusTheLease()
    {
        var store = Scope.CreateStore();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        (await Admin.ListRangeAsync(store.Keys.Ready("default", 0))).Should().Equal([(RedisValue)id.Value]);

        ClaimedJob? claimed = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => claimed = await store.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), Ct));

        claimed!.Job.Id.Should().Be(id);
        (await Admin.ListRangeAsync(store.Keys.Ready("default", 0))).Should().BeEmpty();
        (await Admin.ListRangeAsync(store.Keys.Working("default", _node))).Should().Equal([(RedisValue)id.Value]);
        var deadline = CallTime(lines) + Microseconds(_lease);
        (await Admin.SortedSetScoreAsync(store.Keys.Leases, id.Value)).Should().Be(deadline);
        Microseconds(claimed.Job.LeaseExpiresAt!.Value - DateTimeOffset.UnixEpoch).Should().Be(deadline);
    }

    [Fact]
    [Trait("Req", "TECH-62")]
    public async Task ARenewal_MovesTheJobsScoreInTheLeaseSet_ToItsNewDeadline()
    {
        var store = Scope.CreateStore();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), Ct))!;
        var first = await Admin.SortedSetScoreAsync(store.Keys.Leases, id.Value);
        Scope.PassTime(TimeSpan.FromSeconds(30));

        DateTimeOffset? renewed = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => renewed = await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct));

        var deadline = CallTime(lines) + Microseconds(_lease);
        Microseconds(renewed!.Value - DateTimeOffset.UnixEpoch).Should().Be(deadline);
        var score = await Admin.SortedSetScoreAsync(store.Keys.Leases, id.Value);
        score.Should().Be(deadline);
        score.Should().BeGreaterThan(first!.Value + Microseconds(TimeSpan.FromSeconds(30)) - 1);
    }

    [Fact]
    [Trait("Req", "TECH-62")]
    [Trait("Req", "TECH-59")]
    public async Task Recovery_TakesOnlyTheLeasesPastByTheServersClock_WithTheNodesClockADayAhead()
    {
        var store = Scope.CreateStore(clock: new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(1)));
        var ids = (await store.CreateJobsAsync([new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], "client", Ct)).Select(c => c.JobId).ToList();
        var shortLease = (await store.ClaimJobByIdAsync(ids[0], _node, TimeSpan.FromSeconds(30), Ct)).Claimed!;
        var longLease = (await store.ClaimJobByIdAsync(ids[1], _node, TimeSpan.FromMinutes(10), Ct)).Claimed!;

        (await store.RecoverExpiredLeasesAsync(10, _node, Ct)).Should().BeEmpty("no deadline has passed by the server's clock, whatever the node's says");
        Scope.PassTime(TimeSpan.FromMinutes(1));
        var recovered = await store.RecoverExpiredLeasesAsync(10, _node, Ct);

        recovered.Select(j => (j.Id, j.State)).Should().Equal((shortLease.Job.Id, JobState.Enqueued));
        (await Admin.SortedSetRangeByRankAsync(store.Keys.Leases)).Should().Equal([(RedisValue)longLease.Job.Id.Value], "the lease that has not passed is left alone");
        (await Admin.ListRangeAsync(store.Keys.Working("default", _node))).Should().Equal([(RedisValue)longLease.Job.Id.Value]);
        (await Admin.ListRangeAsync(store.Keys.Ready("default", 0))).Should().Equal([(RedisValue)shortLease.Job.Id.Value]);
    }

    [Fact]
    [Trait("Req", "TECH-62")]
    [Trait("Req", "INV-103")]
    public async Task ClaimersOnSeveralStoresAtOnce_TakeEachJobOnce_AndNoJobIsEverInTwoWorkingLists()
    {
        const int jobs = 48;
        const int storeCount = 3;
        const int claimersPerStore = 2;
        var stores = Enumerable.Range(0, storeCount).Select(_ => Scope.CreateStore()).ToList();
        var ids = (await stores[0].CreateJobsAsync([.. Enumerable.Range(0, jobs).Select(_ => new NewJob("PlainJob", "{}", "default"))], "client", Ct))
            .Select(c => c.JobId.Value).ToList();
        var nodes = Enumerable.Range(0, storeCount * claimersPerStore).Select(i => $"node-{i}").ToList();
        RedisKey[] working = [.. nodes.Select(n => stores[0].Keys.Working("default", n))];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimed = nodes.Select(_ => new List<(string Id, string Token)>()).ToList();
        using var done = new CancellationTokenSource();

        var claimers = nodes.Select((node, n) => Task.Run(async () =>
        {
            await start.Task;
            while (await stores[n % storeCount].ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], _lease), Ct) is { } job)
            {
                claimed[n].Add((job.Job.Id.Value, job.LeaseToken));
            }
        }, Ct)).ToList();
        var samples = Task.Run(async () =>
        {
            var taken = new List<string[]>();
            await start.Task;
            while (!done.IsCancellationRequested)
            {
                taken.Add((string[])(await Admin.ScriptEvaluateAsync(_readWorkingLists, working))!);
            }

            return taken;
        }, Ct);
        start.SetResult();
        await Task.WhenAll(claimers);
        await done.CancelAsync();

        var all = claimed.SelectMany(c => c).ToList();
        all.Select(c => c.Id).Should().BeEquivalentTo(ids, "every job is claimed exactly once");
        all.Select(c => c.Token).Should().OnlyHaveUniqueItems();
        (await samples).Append((string[])(await Admin.ScriptEvaluateAsync(_readWorkingLists, working))!)
            .Should().OnlyContain(sample => sample.Length == sample.Distinct().Count(), "no job is in two working lists at any moment");
        for (var n = 0; n < nodes.Count; n++)
        {
            (await Admin.ListRangeAsync(working[n])).Select(v => (string)v!).Should().BeEquivalentTo(claimed[n].Select(c => c.Id));
            foreach (var (id, token) in claimed[n])
            {
                (await Admin.HashGetAsync(stores[0].Keys.Job(id), [RedisJobFields.LeaseOwner, RedisJobFields.LeaseToken]))
                    .Select(v => (string?)v).Should().Equal(nodes[n], token);
            }
        }

        (await Admin.SortedSetLengthAsync(stores[0].Keys.Leases)).Should().Be(jobs);
        (await Admin.ListLengthAsync(stores[0].Keys.Ready("default", 0))).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-62")]
    public async Task AClaim_TakesAClaimableJob_Behind150JobsOfAHeldConcurrencyKey_InOneScriptCall()
    {
        var store = Scope.CreateStore();
        var claim = new JobClaim(_node, ["default"], ["PlainJob"], _lease);
        var held = await store.CreateJobsAsync([.. Enumerable.Range(0, 151).Select(_ => new NewJob("PlainJob", "{}", "default", concurrencyKey: "tenant-1"))], "client", Ct);
        var claimable = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(held[0].JobId, "the key admits one job at a time, and it is first");

        ClaimedJob? claimed = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => claimed = await store.ClaimJobAsync(claim, Ct));

        claimed!.Job.Id.Should().Be(claimable, "150 jobs of a held key ahead of it do not hide it");
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Equal(["claim-job"], "one candidate of the held key stands for all of them");
    }

    [Fact]
    [Trait("Req", "TECH-62")]
    [Trait("Req", "TECH-59")]
    public async Task AClaimWhoseScriptTakesNoneOfAFullWindow_ReadsTheNextWindow_AndCallsAgainWithTheSameTime()
    {
        var store = Scope.CreateStore();
        var claim = new JobClaim(_node, ["default"], ["PlainJob"], _lease);
        (await store.SetRateLimitAsync("mailer", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        var limited = await store.CreateJobsAsync([.. Enumerable.Range(0, 151).Select(_ => new NewJob("PlainJob", "{}", "default", rateLimitKey: "mailer"))], "client", Ct);
        var claimable = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(limited[0].JobId, "the first start spends the rate limit");

        ClaimedJob? claimed = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => claimed = await store.ClaimJobAsync(claim, Ct));

        claimed!.Job.Id.Should().Be(claimable, "the second window holds it");
        var sent = CallRecording.Sent(lines);
        CallRecording.ScriptCalls(sent).Should().Equal(["claim-job", "claim-job"], "the first window's 100 candidates are all refused by the rate limit");
        sent.Where(l => l.Command == "TIME").Should().ContainSingle("the call reads the time once");
        CallRecording.Scripts(lines).Select(CallRecording.Time).Distinct().Should().ContainSingle("both script calls take the call's one time");
    }

    [Fact]
    [Trait("Req", "TECH-62")]
    public async Task AClaim_LeavesOutAQueueAtItsLimit_WithoutReadingItsReadyList_AndTakesFromTheNextQueue()
    {
        var store = Scope.CreateStore();
        (await store.SetQueueConcurrencyLimitAsync("busy", 1, Ct)).Should().BeTrue();
        await store.CreateJobsAsync([.. Enumerable.Range(0, 150).Select(_ => new NewJob("PlainJob", "{}", "busy"))], "client", Ct);
        var claimable = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        (await store.ClaimJobAsync(new JobClaim(_node, ["busy"], ["PlainJob"], _lease), Ct)).Should().NotBeNull("the queue's one slot is free");

        ClaimedJob? claimed = null;
        var lines = await CallRecording.RecordAsync(
            Scope, async () => claimed = await store.ClaimJobAsync(new JobClaim(_node, ["busy", "default"], ["PlainJob"], _lease), Ct));

        claimed!.Job.Id.Should().Be(claimable, "the queue listed first is at its limit");
        CallRecording.Sent(lines).Where(l => l.Command == "LRANGE").Select(l => l.Arguments[1])
            .Should().Equal([store.Keys.Ready("default", 0).ToString()], "the queue at its limit is left out before its ready list is read");
    }

    // Every id the working lists hold, read in one step.
    private const string _readWorkingLists = """
        local ids = {}
        for i = 1, #KEYS do
          for _, id in ipairs(redis.call('LRANGE', KEYS[i], 0, -1)) do
            ids[#ids + 1] = id
          end
        end
        return ids
        """;

    private IDatabase Admin => Server.AdminDatabase;

    // The last script call's time: an EVAL that reloads a script after NOSCRIPT repeats the EVALSHA's ARGV.
    private static long CallTime(IReadOnlyList<AttributedLine> lines) => CallRecording.Time(CallRecording.Scripts(lines)[^1]);

    private static long Microseconds(TimeSpan time) => time.Ticks / TimeSpan.TicksPerMicrosecond;
}
