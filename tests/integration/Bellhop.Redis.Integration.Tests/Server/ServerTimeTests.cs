using System.Globalization;
using Bellhop.Redis.Scripts;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The store's time is the server's clock, read with one TIME per store call and passed to its scripts in ARGV[1],
/// whatever the node's clock says; so a script is deterministic: run twice on the same data with the same KEYS and
/// ARGV, it makes the same writes and returns the same reply. The recording check after every test holds each script
/// call's ARGV[1] to a TIME sent before it.
/// </summary>
public sealed class ServerTimeTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-59")]
    public async Task StoreTime_FollowsTheServersClock_NotTheNodesClockSetHoursAway()
    {
        var nodeClock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(5));
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(), clock: nodeClock);
        await host.StartAsync();

        var before = await Server.ServerMicrosecondsAsync();
        var now = await host.Store.GetUtcNowAsync(Ct);
        var after = await Server.ServerMicrosecondsAsync();

        var microseconds = (now - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
        microseconds.Should().BeInRange(before - 1_000_000, after + 1_000_000, "the store reads the server's clock");
        (now - DateTimeOffset.UnixEpoch).Ticks.Should().Be(microseconds * TimeSpan.TicksPerMicrosecond, "the server's clock has microseconds");
        (nodeClock.GetUtcNow() - now).Should().BeGreaterThan(TimeSpan.FromHours(4), "the node's clock is hours away and is not read");
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    public async Task EachStoreCall_SendsAtMostOneTime_AndEveryCallThatRunsAScriptExactlyOne()
    {
        var store = Scope.CreateStore();

        (await TimesDuringAsync(() => store.MigrateAsync(Ct))).Should().Be(1, "migrating an empty prefix runs two scripts");
        (await TimesDuringAsync(() => store.MigrateAsync(Ct))).Should().Be(1, "migrating a current prefix runs the release script");
        (await TimesDuringAsync(() => store.GetUtcNowAsync(Ct))).Should().Be(1);
        (await TimesDuringAsync(() => store.GetSchemaAsync(Ct))).Should().Be(0, "reading the version runs no script");
        (await TimesDuringAsync(() => store.GetCapabilitiesAsync(Ct))).Should().Be(0);
    }

    public static TheoryData<string> ScriptCases => new(Cases.Keys);

    [Theory]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-60")]
    [MemberData(nameof(ScriptCases))]
    public async Task Script_RunTwiceOnTheSameDataWithTheSameKeysAndArgv_MakesTheSameWritesAndReturnsTheSameReply(string name)
    {
        var (script, setUp, keys, arguments, expected) = Cases[name];
        var multiplexer = await Scope.ConnectAsync();
        var database = multiplexer.GetDatabase(0);
        var now = await TimeAsync(multiplexer);
        var runs = new List<(string Reply, IReadOnlyList<string> Keys)>();
        RedisKey[] declared = [.. keys.Select(k => (RedisKey)(Scope.Prefix + k))];

        for (var run = 0; run < 2; run++)
        {
            await ClearAsync();
            await setUp(Server.AdminDatabase, Scope.Prefix);
            string reply;
            try
            {
                reply = (await script.EvaluateAsync(database, declared, now, Prefixed(arguments))).ToString();
            }
            catch (RedisServerException exception)
            {
                reply = "error: " + exception.Message;
            }

            runs.Add((reply, await SnapshotAsync()));
        }

        runs[0].Reply.Should().StartWith(expected);
        runs[1].Reply.Should().Be(runs[0].Reply);
        runs[1].Keys.Should().Equal(runs[0].Keys, "the second run wrote what the first did");
    }

    public static TheoryData<string> StaleCases => new(Cases.Where(c => c.Value.Reply == "STALE").Select(c => c.Key));

    // The store reads again after STALE and runs the script once more on what it read, so the first run must not have
    // written anything.
    [Theory]
    [Trait("Req", "TECH-57")]
    [MemberData(nameof(StaleCases))]
    public async Task Script_ThatAnswersStale_HasChangedNothing(string name)
    {
        var (script, setUp, keys, arguments, _) = Cases[name];
        var multiplexer = await Scope.ConnectAsync();
        await setUp(Server.AdminDatabase, Scope.Prefix);
        var before = await SnapshotAsync();

        var reply = await script.EvaluateAsync(multiplexer.GetDatabase(0), [.. keys.Select(k => (RedisKey)(Scope.Prefix + k))], await TimeAsync(multiplexer), Prefixed(arguments));

        reply.ToString().Should().Be("STALE");
        (await SnapshotAsync()).Should().Equal(before);
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    public void EveryScript_HasADeterminismCase()
    {
        Cases.Values.Select(c => c.Script.Name).Distinct().Should().BeEquivalentTo(RedisScripts.All.Select(s => s.Name));
    }

    private const string _token = "token-of-this-call";

    /// <summary>
    /// The data each script runs on, by case: the script, how the admin connection sets the data up under the prefix, the
    /// KEYS after the prefix, ARGV from ARGV[2] on, and the start of the reply.
    /// </summary>
    private static Dictionary<string, (RedisScript Script, Func<IDatabase, string, Task> SetUp, string[] Keys, RedisValue[] Arguments, string Reply)> Cases { get; } = new()
    {
        ["migrate-layout, the caller holding the lock of an empty store"] = (RedisScripts.MigrateLayout, (db, p) => Lock(db, p, _token), ["{_shared}:store", "{_shared}:migration-lock"], [_token, 0, 1], "1"),
        ["migrate-layout, a store another node migrated"] = (RedisScripts.MigrateLayout, async (db, p) =>
        {
            await Lock(db, p, _token);
            await db.HashSetAsync(p + "{_shared}:store", "layout", "1");
        }, ["{_shared}:store", "{_shared}:migration-lock"], [_token, 0, 1], "1"),
        ["migrate-layout, a lock another node took"] = (RedisScripts.MigrateLayout, (db, p) => Lock(db, p, "another-node"), ["{_shared}:store", "{_shared}:migration-lock"], [_token, 0, 1], "error: LOCKLOST"),
        ["migrate-layout, a lock that expired"] = (RedisScripts.MigrateLayout, (_, _) => Task.CompletedTask, ["{_shared}:store", "{_shared}:migration-lock"], [_token, 0, 1], "error: LOCKLOST"),
        ["release-migration-lock, the caller's lock"] = (RedisScripts.ReleaseMigrationLock, (db, p) => Lock(db, p, _token), ["{_shared}:migration-lock"], [_token], "1"),
        ["release-migration-lock, another node's lock"] = (RedisScripts.ReleaseMigrationLock, (db, p) => Lock(db, p, "another-node"), ["{_shared}:migration-lock"], [_token], "0"),
        ["release-migration-lock, no lock"] = (RedisScripts.ReleaseMigrationLock, (_, _) => Task.CompletedTask, ["{_shared}:migration-lock"], [_token], "0"),
        ["restore-layout, a store hash a flush erased"] = (RedisScripts.RestoreLayout, (_, _) => Task.CompletedTask, ["{_shared}:store"], [1], "1"),
        ["restore-layout, a newer layout a migration must judge"] = (RedisScripts.RestoreLayout,
            (db, p) => db.HashSetAsync(p + "{_shared}:store", "layout", "2"), ["{_shared}:store"], [1], "2"),
        ["create-jobs, one job into an empty namespace"] = (RedisScripts.CreateJobs, (_, _) => Task.CompletedTask, CreateOneKeys, CreateOneArguments("0"), ""),
        ["create-jobs, a store's first job, which records its namespace"] = (RedisScripts.CreateJobs, (_, _) => Task.CompletedTask,
            [.. CreateOneKeys, "{_shared}:namespaces"], CreateOneArguments("13"), ""),
        ["create-jobs, a unique key an active job holds"] = (RedisScripts.CreateJobs, async (db, p) =>
        {
            await db.ExecuteAsync("SET", p + "{_shared}{default}:sequence", "1");
            await db.ExecuteAsync("SET", p + "{_shared}{default}:unique:order-7", _id1);
            await db.HashSetAsync(p + _job1, "state", "1");
        }, ["{_shared}{default}:sequence", _job2, _job2 + ":history", _job2 + ":entries", _job2 + ":continuations",
            "{_shared}{default}:state:enqueued", _ready, _priorities, "{_shared}{default}:enqueued", "{_shared}{default}:unique:order-7", _job1, "{_shared}{default}:queues",
            "{_shared}{default}:queues:by-name"],
            ["1", "1", "2", "1", "", "{_shared}{default}:wake", "0", "0", "default", "1", "13",
                "1", "0", "6", "7", "8", "9", "", "10", _id1, "11", "i", _middle, "{_shared}{default}:queue:mail:wake", "PlainJob", "mail", "{}", "3", "0", "3000000000", "0", "0", "0", "0", "0", "12", "13",
                "0", "0"], ""),
        ["create-jobs, a continuation of a succeeded job"] = (RedisScripts.CreateJobs, async (db, p) =>
        {
            await db.ExecuteAsync("SET", p + "{_shared}{default}:sequence", "1");
            await db.HashSetAsync(p + _job1, [new("seq", "1"), new("state", "3")]);
        }, ["{_shared}{default}:sequence", _job2, _job2 + ":history", _job2 + ":entries", _job2 + ":continuations", "{_shared}{default}:state:enqueued", _ready, _priorities,
            "{_shared}{default}:enqueued", "{_shared}{default}:queue:mail:jobs", "{_shared}{default}:queues", "{_shared}{default}:state:awaiting", "{_shared}{default}:state:cancelled",
            "{_shared}{default}:finished:cancelled", "{_shared}{default}:batch-sequence", "{_shared}{default}:batches:finished", _job1, _job1 + ":continuations",
            "{_shared}{default}:queues:by-name"],
            ["1", "1", "2", "1", "", "{_shared}{default}:wake", "53", "0", "default", "1", "13",
                "p", "0", "6", "7", "8", "9", "", "0", "", "0", "i", _middle, "{_shared}{default}:queue:mail:wake", "PlainJob", "mail", "{}", "3", "0", "3000000000",
                "0", "1", "10", "queue:mail:jobs", "0", "0", "0", "11", "19", "0", "0",
                "0", "k", "17", "18", "0", "", "", "", "", "0",
                "12", "13", "14", "604800", _prefix, "", "", "15", "0", "0", "0", "16", "0"], ""),
        ["claim-job, the one enqueued job"] = (RedisScripts.ClaimJob, Marked(EnqueuedJob), [.. ClaimKeys, _generation, _reset], [.. ClaimArguments("next"), .. Seen(ClaimKeys)], ""),
        ["claim-job, a job claimed by id in a paused queue"] = (RedisScripts.ClaimJob, Marked(async (db, p) =>
        {
            await EnqueuedJob(db, p);
            await db.HashSetAsync(p + "{_shared}:processing", "paused:mail", "1");
        }), [.. ClaimKeys, _generation, _reset], [.. ClaimArguments("id"), .. Seen(ClaimKeys)], "2 element(s)"),
        ["claim-job, a worker's claim after a flush"] = (RedisScripts.ClaimJob, EnqueuedJob, [.. ClaimKeys, _generation, _reset], [.. ClaimArguments("next"), .. Seen(ClaimKeys, "5", "1")], "1 element(s)"),
        ["end-runs, a success"] = (RedisScripts.EndRuns, Marked(ProcessingJob), [.. EndKeys, _generation, _reset], [.. EndArguments("succeed", _token1), .. Seen(EndKeys)], ""),
        ["end-runs, a run under another token"] = (RedisScripts.EndRuns, Marked(ProcessingJob), [.. EndKeys, _generation, _reset], [.. EndArguments("succeed", "another-token"), .. Seen(EndKeys)], ""),
        ["renew-lease, the run's lease"] = (RedisScripts.RenewLease, Marked(ProcessingJob), [_job1, "{_shared}{default}:leases", _generation, _reset], [_id1, _token1, "60000000", "3", "4", "", ""], ""),
        ["renew-lease, another token"] = (RedisScripts.RenewLease, Marked(ProcessingJob), [_job1, "{_shared}{default}:leases", _generation, _reset], [_id1, "another-token", "60000000", "3", "4", "", ""], ""),
        ["record-detachment, an attempt of the job"] = (RedisScripts.RecordDetachment, ProcessingJob, [_job1], [_token1, "1", "0"], "1"),
        ["record-detachment, a claim the job never had"] = (RedisScripts.RecordDetachment, ProcessingJob, [_job1], [_id1 + "-2", "2", "0"], "0"),
        ["cancel-job, an enqueued job"] = (RedisScripts.CancelJob, EnqueuedJob, CancelKeys, CancelArguments, ""),
        ["cancel-job, a processing job"] = (RedisScripts.CancelJob, ProcessingJob, CancelKeys, CancelArguments, ""),
        ["cancel-job, a continuation added since the store read"] = (RedisScripts.CancelJob, async (db, p) =>
        {
            await EnqueuedJob(db, p);
            await db.SortedSetAddAsync(p + _job1 + ":continuations", _id2, 2);
        }, CancelKeys, CancelArguments, "STALE"),
        ["requeue-job, a succeeded job kept for a week"] = (RedisScripts.RequeueJob, async (db, p) =>
        {
            await db.HashSetAsync(p + _job1, [new("seq", "1"), new("state", "3"), new("queue", "mail"), new("priority", "0"), new("attempt", "1")]);
            await db.ListRightPushAsync(p + _job1 + ":history", "an entry");
            await db.KeyExpireAsync(p + _job1, TimeSpan.FromDays(7));
            await db.KeyExpireAsync(p + _job1 + ":history", TimeSpan.FromDays(7));
            await db.SortedSetAddAsync(p + "{_shared}{default}:state:succeeded", _id1, 1);
            await db.SortedSetAddAsync(p + "{_shared}{default}:finished:succeeded", _id1, 1);
        }, RequeueKeys, [_id1, "", _afterFrom, "0", "", "", "{_shared}{default}:queue:mail:wake", "{_shared}{default}:wake", "0", "0", "0", "0", "0"], ""),
        ["requeue-job, an enqueued job"] = (RedisScripts.RequeueJob, EnqueuedJob, RequeueKeys,
            [_id1, "", _afterFrom, "0", "", "", "{_shared}{default}:queue:mail:wake", "{_shared}{default}:wake", "0", "0", "0", "0", "0"], ""),
        ["remove-jobs, an enqueued job deleted with an index entry"] = (RedisScripts.RemoveJobs, async (db, p) =>
        {
            await EnqueuedJob(db, p);
            await db.SetAddAsync(p + _job1 + ":entries", "queue:mail:jobs");
            await db.SortedSetAddAsync(p + "{_shared}{default}:queue:mail:jobs", _id1, 1);
        }, [.. RemoveKeys, "{_shared}{default}:queue:mail:jobs"], RemoveArguments("delete", "", ["queue:mail:jobs"], [_id1], ["27"]), ""),
        ["remove-jobs, entries the store did not read"] = (RedisScripts.RemoveJobs, async (db, p) =>
        {
            await EnqueuedJob(db, p);
            await db.SetAddAsync(p + _job1 + ":entries", "queue:mail:jobs");
        }, RemoveKeys, RemoveArguments("delete", "", [], [], []), "STALE"),
        ["remove-jobs, a succeeded job past its retention"] = (RedisScripts.RemoveJobs, async (db, p) =>
        {
            await db.HashSetAsync(p + _job1, [new("seq", "1"), new("state", "3"), new("name", "PlainJob"), new("queue", "mail"), new("priority", "0"), new("changed", "5")]);
            await db.SortedSetAddAsync(p + "{_shared}{default}:state:succeeded", _id1, 1);
            await db.SortedSetAddAsync(p + "{_shared}{default}:finished:succeeded", _id1, 5);
        }, RemoveKeys, RemoveArguments("expired", "10", [], [], []), ""),
        ["enqueue-jobs, a due scheduled job"] = (RedisScripts.EnqueueJobs, async (db, p) =>
        {
            await db.HashSetAsync(p + _job1, [new("seq", "1"), new("state", "0"), new("queue", "mail"), new("priority", "0")]);
            await db.SortedSetAddAsync(p + "{_shared}{default}:scheduled", _id1, 1);
            await db.SortedSetAddAsync(p + "{_shared}{default}:state:scheduled", _id1, 1);
        }, EnqueueKeys, EnqueueArguments, ""),
        ["enqueue-jobs, a job no longer scheduled"] = (RedisScripts.EnqueueJobs, EnqueuedJob, EnqueueKeys, EnqueueArguments, ""),
        ["mark-unroutable, a job no live node can run"] = (RedisScripts.MarkUnroutable, EnqueuedJob, UnroutableKeys, ["(0", "0", "1", _id1, "5", "6", "7", "8", "9", "0", "1", _middle, "0", "0"], ""),
        ["mark-unroutable, a live node the store did not read"] = (RedisScripts.MarkUnroutable, async (db, p) =>
        {
            await EnqueuedJob(db, p);
            await db.SortedSetAddAsync(p + "{_shared}{default}:nodes", "node2", 5);
        }, UnroutableKeys, ["(0", "0", "1", _id1, "5", "6", "7", "8", "9", "0", "1", _middle, "0", "0"], "STALE"),
        ["set-processing-control, a queue resumed"] = (RedisScripts.SetProcessingControl, (db, p) => db.HashSetAsync(p + "{_shared}:processing", "paused:mail", "1"),
            ["{_shared}:processing"], ["paused:mail", "", "pause", "{_shared}:controls"], "1"),
        ["set-processing-control, a limit as it already was"] = (RedisScripts.SetProcessingControl, (db, p) => db.HashSetAsync(p + "{_shared}:processing", "limit:mail", "2"),
            ["{_shared}:processing"], ["limit:mail", "2", "limit", "{_shared}:controls"], "0"),
        ["set-throttle, a rate limit removed with its starts"] = (RedisScripts.SetThrottle, async (db, p) =>
        {
            await db.HashSetAsync(p + "{_shared}:throttles", "rate:smtp", "5:60000000:fixed");
            await db.SortedSetAddAsync(p + "{_shared}:starts:smtp", _token1, 1);
        }, ["{_shared}:throttles", "{_shared}:starts:smtp"], ["rate", "rate:smtp", "", "{_shared}:controls"], "1"),
        ["set-throttle, a Max raised"] = (RedisScripts.SetThrottle, (_, _) => Task.CompletedTask,
            ["{_shared}:throttles", "{_shared}:starts:tenant"], ["max", "max:tenant", "3", "{_shared}:controls"], "1"),
        ["record-heartbeat, beside a stale node"] = (RedisScripts.RecordHeartbeat, (db, p) => db.SortedSetAddAsync(p + "{_shared}{default}:nodes", "node2", 5),
            ["{_shared}{default}:nodes", "{_shared}{default}:node-heartbeats", "{_shared}{default}:node:node1"],
            ["node1", "8:PlainJob", "", "10", "86400", "1", "", "500"], "1"),
        ["record-heartbeat, a store's first, which records its namespace"] = (RedisScripts.RecordHeartbeat, (_, _) => Task.CompletedTask,
            ["{_shared}{default}:nodes", "{_shared}{default}:node-heartbeats", "{_shared}{default}:node:node1", "{_shared}:namespaces"],
            ["node1", "8:PlainJob", "", "10", "86400", "1", "default", "500"], "1"),
        ["record-node-stopped, a node with a record"] = (RedisScripts.RecordNodeStopped, (db, p) => db.HashSetAsync(p + "{_shared}{default}:node:node1", "heartbeat", "5"),
            ["{_shared}{default}:node:node1"], [], "1"),
        ["record-node-stopped, a node without one"] = (RedisScripts.RecordNodeStopped, (_, _) => Task.CompletedTask, ["{_shared}{default}:node:node1"], [], "0"),
        ["create-api-key, a key that expires into an empty namespace"] = (RedisScripts.CreateApiKey, (_, _) => Task.CompletedTask,
            [.. ApiKeyKeys, "{_shared}{default}:api-keys:by-dashboard:basic"], [_keyHash1, "ci", _activeRecord, _expiry], "1"),
        ["create-api-key, a name another key holds"] = (RedisScripts.CreateApiKey, ActiveApiKey, [.. ApiKeyKeys, "{_shared}{default}:api-keys:by-dashboard:basic"], [_keyHash2, "ci", _activeRecord, ""], "0"),
        ["revoke-api-key, an active key"] = (RedisScripts.RevokeApiKey, ActiveApiKey, ApiKeyKeys, ["ci"], "revoked"),
        ["revoke-api-key, a key marked expired"] = (RedisScripts.RevokeApiKey,
            (db, p) => ApiKeyAsync(db, p, "2" + _activeRecord[1..], expiring: false), ApiKeyKeys, ["ci"], "not-active"),
        ["expire-api-keys, an active key at its expiry"] = (RedisScripts.ExpireApiKeys, ActiveApiKey, [ApiKeyKeys[0], ApiKeyKeys[2]], [_expiry], "1"),
        ["expire-api-keys, an active key before its expiry"] = (RedisScripts.ExpireApiKeys, ActiveApiKey, [ApiKeyKeys[0], ApiKeyKeys[2]], ["1796279455999999"], "0"),
        ["write-node-sample, a new node and time"] = (RedisScripts.WriteNodeSample, (_, _) => Task.CompletedTask,
            NodeSampleKeys, [_sampleName, _sampleTime, _sampleRecord, _sampleNode], "1"),
        ["write-node-sample, a node and time held"] = (RedisScripts.WriteNodeSample, NodeSampleAsync,
            NodeSampleKeys, [_sampleName, _sampleTime, "4598175219545276416:1:1:0:0::", _sampleNode], "0"),
        ["remove-node-samples, a sample before the time"] = (RedisScripts.RemoveNodeSamples, NodeSampleAsync, NodeSampleKeys, ["1796279456000001", "500", "1", _sampleName, "4"], "1"),
        ["remove-node-samples, a sample at the time"] = (RedisScripts.RemoveNodeSamples, NodeSampleAsync, NodeSampleKeys, [_sampleTime, "500", "1", _sampleName, "4"], "0"),
        ["remove-node-samples, a sample another removal took"] = (RedisScripts.RemoveNodeSamples, (_, _) => Task.CompletedTask, NodeSampleKeys,
            ["1796279456000001", "500", "1", _sampleName, "4"], "0"),
        ["record-launch, the first of a namespace"] = (RedisScripts.RecordLaunch, (_, _) => Task.CompletedTask, LaunchKeys, [_launchRecord, "1000"], "1"),
        ["record-launch, past the launches it keeps"] = (RedisScripts.RecordLaunch, ThreeLaunches, LaunchKeys, [_launchRecord, "2"], "4"),
        ["page-names, a page after a cursor no name holds"] = (RedisScripts.PageNames,
            (db, p) => db.SortedSetAddAsync(p + "{_shared}{default}:queues:by-name", [new("a", 0), new("b1", 0), new("b2", 0), new("c", 0)]),
            ["{_shared}{default}:queues:by-name"], ["b", "2"], "2 element(s)"),
        ["append-job-log, lines past the limit of a held job"] = (RedisScripts.AppendJobLog, ProcessingJob, [_job1, _job1 + ":log"],
            [_token1, "10", "", "2", "4", "4:line", "8", "8:too long"], "TRUNCATED"),
        ["append-job-log, a run that does not hold the job"] = (RedisScripts.AppendJobLog, ProcessingJob, [_job1, _job1 + ":log"],
            ["another-token", "10", "", "1", "4", "4:line"], "NOTHELD"),
        ["set-job-progress, the run's job"] = (RedisScripts.SetJobProgress, ProcessingJob, [_job1], [_token1, "0.5", "1", "half way"], "1"),
        ["set-job-progress, another token"] = (RedisScripts.SetJobProgress, ProcessingJob, [_job1], ["another-token", "0.5", "", ""], "0"),
        ["set-index-entry, an entry added"] = (RedisScripts.SetIndexEntry, (_, _) => Task.CompletedTask,
            ["{_shared}{default}:index:customer:42", _job1 + ":entries"], ["add", _id1, "1", "index:customer:42", "", "42"], "1"),
        ["set-index-entry, an entry removed that was never there"] = (RedisScripts.SetIndexEntry, (_, _) => Task.CompletedTask,
            ["{_shared}{default}:index:customer:42", _job1 + ":entries"], ["remove", _id1, "1", "index:customer:42", "", "42"], "0"),
        ["add-job-tag, a tag added by the run"] = (RedisScripts.AddJobTag, ProcessingJob,
            [_job1, "{_shared}{default}:index:tag:vip", _job1 + ":entries", "{_shared}{default}:tags", "{_shared}{default}:tag-sequence"], [_token1, "", "3:vip", _id1, "index:tag:vip", "vip"], "1"),
        ["count-jobs, jobs in two states and outcomes on both sides of the window"] = (RedisScripts.CountJobs, async (db, p) =>
        {
            await EnqueuedJob(db, p);
            await db.SortedSetAddAsync(p + "{_shared}{default}:state:succeeded", "0000000000000000002", 2);
            await db.SortedSetAddAsync(p + "{_shared}{default}:runs:succeeded", [new("0000000000000000002-1", 5), new("0000000000000000002-2", 50)]);
            await db.SortedSetAddAsync(p + "{_shared}{default}:runs:failed", "0000000000000000002-3", 7);
        }, [.. CountKeys], ["(10"], ""),
        ["write-recurring, a job added to an empty namespace"] = (RedisScripts.WriteRecurring, (_, _) => Task.CompletedTask,
            [.. AddRecurringKeys, _generation, _reset, _occurrenceIds], [.. AddRecurringArguments("0", "27"), .. Seen(AddRecurringKeys)], "2 element(s)"),
        ["write-recurring, a store's first add, which records its namespace"] = (RedisScripts.WriteRecurring, (_, _) => Task.CompletedTask,
            [.. AddRecurringKeys, "{_shared}:namespaces", _generation, _reset, _occurrenceIds], [.. AddRecurringArguments("25", "28"), "26", "27", "", ""], "2 element(s)"),
        ["decide-occurrences, the first occurrence, which starts"] = (RedisScripts.DecideOccurrences, Marked((_, _) => Task.CompletedTask),
            [.. OccurrenceKeys, _job1, _job1 + ":history", _job1 + ":entries", _job1 + ":continuations", "{_shared}{default}:state:cancelled", "{_shared}{default}:finished:cancelled",
                "{_shared}{default}:state:enqueued", _ready, _priorities, "{_shared}{default}:enqueued", "{_shared}{default}:queue:mail:jobs", "{_shared}{default}:queues", "{_shared}{default}:state:awaiting",
                "{_shared}{default}:batches:finished", .. RecurringAlertKeys, "{_shared}{default}:queues:by-name", _generation, _reset, _occurrenceIds],
            ["create", "6", "63", "28",
                .. OccurrenceBlock("1", "1", "8", "12", "13", "75"),
                "2", "1", "", "packed job", "33",
                "1", "0", "14", "15", "16", "17", "", "0", "", "0", "i", _middle, "{_shared}{default}:queue:mail:wake", "PlainJob", "mail", "{}", "3", "", "3000000000",
                "0", "1", "18", "queue:mail:jobs", "0", "0", "0", "19", "27", "0", "0",
                "0", "20", "14", "12", "13", "17", "21", "604800", "{_shared}{default}:wake", _prefix, "0", "0",
                .. AlertBlock("22", "30"), "28", "29", "", ""], "2 element(s)"),
        ["remove-misses, one expired record and one not"] = (RedisScripts.RemoveMisses, async (db, p) =>
        {
            await db.SortedSetAddAsync(p + "{_shared}{default}:misses", [new("1", 1), new("2", 2)]);
            await db.SortedSetAddAsync(p + "{_shared}{default}:misses:recorded", [new("1", 5), new("2", 50)]);
            await db.HashSetAsync(p + "{_shared}{default}:misses:records", [new("1", "a record"), new("2", "another")]);
        }, ["{_shared}{default}:misses", "{_shared}{default}:misses:recorded", "{_shared}{default}:misses:records"], ["10", "2", "1", "2"], "1"),
        ["notification-lease, a take of the free lease"] = (RedisScripts.NotificationLease, (_, _) => Task.CompletedTask,
            ["{_shared}:notifications"], ["take", "node1", "1796193116000000"], "3 element(s)"),
        ["notification-lease, a renewal under another token"] = (RedisScripts.NotificationLease, HeldLease,
            ["{_shared}:notifications"], ["renew", "another-token", "1796193116000000"], ""),
        ["publish-notification-rules, under the holder's token"] = (RedisScripts.PublishNotificationRules, HeldLease,
            NotificationKeys, [_leaseToken, "packed rules", "1", "dead-letters"], "1"),
        ["write-notification-delivery, a rule's firing under the holder's token"] = (RedisScripts.WriteNotificationDelivery, HeldLease,
            NotificationKeys, ["fire", _leaseToken, "dead-letters", _id1, "1796193656000000", "2"], "7 element(s)"),
        ["write-notification-delivery, a digest pass under another token"] = (RedisScripts.WriteNotificationDelivery, HeldLease,
            NotificationKeys, ["digests", "another-token", "digest", "500"], ""),
        ["write-notification-delivery, a test of a rule never published"] = (RedisScripts.WriteNotificationDelivery, (_, _) => Task.CompletedTask,
            NotificationKeys, ["test", "node1", "dead-letters", "test"], ""),
        ["evaluate-notification-rule, the first evaluation of a version"] = (RedisScripts.EvaluateNotificationRule, HeldLease,
            [.. NotificationKeys, "{_shared}:alert-versions", "{_shared}:alert-events:dead-letters", "{_shared}:alert-readers:dead-letters",
                "{_shared}:alert-marks:dead-letters"],
            [_leaseToken, "events", "12:dead-letters1:0~~", "", "dead-letters", "1796193656000000", "1000", "1000", "1796192756000000", "",
                "1", "e", "16", "17", "18", "0", "0", "0", "0"], "3 element(s)"),
        ["evaluate-notification-rule, a dead-letter after the version's point"] = (RedisScripts.EvaluateNotificationRule, async (db, p) =>
        {
            await HeldLease(db, p);
            await db.HashSetAsync(p + "{_shared}:alert-versions", "12:dead-letters1:0~~", "1:4:4:1796192756000000:");
            await db.SortedSetAddAsync(p + "{_shared}:alert-readers:dead-letters", "1", 4);
            await db.SortedSetAddAsync(p + "{_shared}:alert-events:dead-letters", "5:default:" + _id1, 5);
        }, [.. NotificationKeys, "{_shared}:alert-versions", "{_shared}:alert-events:dead-letters", "{_shared}:alert-readers:dead-letters",
                "{_shared}:alert-marks:dead-letters"],
            [_leaseToken, "events", "12:dead-letters1:0~~", "1:4:4:1796192756000000:", "dead-letters", "1796193656000000", "1000", "1000", "1796192756000000", "",
                "1", "e", "16", "17", "18", "5", "1", "5", "1", _id1, "0", "0"], "3 element(s)"),
        ["evaluate-notification-rule, a version another evaluation moved"] = (RedisScripts.EvaluateNotificationRule, async (db, p) =>
        {
            await HeldLease(db, p);
            await db.HashSetAsync(p + "{_shared}:alert-versions", "12:dead-letters1:0~~", "1:6:6:1796192756000000:");
        }, [.. NotificationKeys, "{_shared}:alert-versions", "{_shared}:alert-events:dead-letters", "{_shared}:alert-readers:dead-letters",
                "{_shared}:alert-marks:dead-letters"],
            [_leaseToken, "events", "12:dead-letters1:0~~", "1:4:4:1796192756000000:", "dead-letters", "1796193656000000", "1000", "1000", "1796192756000000", "1",
                "1", "e", "16", "17", "18", "5", "0", "0", "0"], "STALE"),
        ["generation, a worker's first read of an empty server"] = (RedisScripts.Generation, (_, _) => Task.CompletedTask,
            [_generation, _reset], ["read", "", "1", "2", "", "1"], "2 element(s)"),
        ["generation, a worker's read of a marker older than it saw"] = (RedisScripts.Generation, Marked((_, _) => Task.CompletedTask),
            [_generation, _reset], ["read", "", "1", "2", "9", "1"], "2 element(s)"),
        ["generation, an advance of the marker the node saw"] = (RedisScripts.Generation, Marked((_, _) => Task.CompletedTask),
            [_generation, _reset], ["advance", "5", "1", "2", "5", "1"], "2 element(s)"),
        ["generation, a clear of the value reconciled"] = (RedisScripts.Generation, (db, p) => db.HashSetAsync(p + _generation, [new("marker", "5"), new("reconciling", "5"), new("last-reset", "5")]),
            [_generation, _reset], ["clear", "5", "1", "2", "5", "1"], "2 element(s)"),
        ["reset-record, a check that writes a missing record again"] = (RedisScripts.ResetRecord, (_, _) => Task.CompletedTask,
            [_reset], ["check", "5"], "4 element(s)"),
        ["reset-record, an acknowledgement of the reset recorded"] = (RedisScripts.ResetRecord,
            (db, p) => db.HashSetAsync(p + _reset, [new("state", "unacknowledged"), new("reset", "5")]),
            [_reset], ["acknowledge", "5"], "4 element(s)"),
        ["recreate-run, a run whose record a flush erased, while the marker is flagged"] = (RedisScripts.RecreateRun,
            (db, p) => db.HashSetAsync(p + _generation, [new("marker", "9"), new("reconciling", "9"), new("last-reset", "9")]),
            [.. RecreateKeys, _generation, _reset], [.. RecreateArguments, .. Seen(RecreateKeys)], "2 element(s)"),
        ["recreate-run, the outcome of a run whose record a flush erased"] = (RedisScripts.RecreateRun,
            (db, p) => db.HashSetAsync(p + _generation, [new("marker", "9"), new("reconciling", "9"), new("last-reset", "9")]),
            [.. OutcomeKeys, _generation, _reset], [.. OutcomeArguments, .. Seen(OutcomeKeys)], "2 element(s)"),
        ["add-job-tag, tags changed since they were read"] = (RedisScripts.AddJobTag, async (db, p) =>
        {
            await ProcessingJob(db, p);
            await db.HashSetAsync(p + _job1, "tags", "4:team");
        }, [_job1, "{_shared}{default}:index:tag:vip", _job1 + ":entries", "{_shared}{default}:tags", "{_shared}{default}:tag-sequence"], [_token1, "", "3:vip", _id1, "index:tag:vip", "vip"], "STALE"),
    };

    private const string _keyHash1 = "1d1b6a7c6e0a4c0f9f2e5c3b8a7d6e5f4c3b2a1908f7e6d5c4b3a29180706050";

    private const string _keyHash2 = "2d1b6a7c6e0a4c0f9f2e5c3b8a7d6e5f4c3b2a1908f7e6d5c4b3a29180706050";

    private const string _expiry = "1796279456000000";

    // An Active operate key named ci, created a day before its expiry by a creator whose name holds a colon.
    private const string _activeRecord = "0:1:1796193056000000:" + _expiry + ":ci:basic:operator";

    private const string _sampleTime = "1796279456000000";

    // A sample of a node whose id holds a colon, as write-node-sample names it: its time, then its node.
    private const string _sampleNode = "node:1";

    private const string _sampleName = _sampleTime + ":" + _sampleNode;

    // A share of 0.5 as its double's bits, 4 jobs in flight of a concurrency of 8, and a utilisation of 0.5.
    private const string _sampleRecord = "4602678819172646912:210000000:64000000:2:4:8:4602678819172646912";

    private static string[] NodeSampleKeys =>
    [
        "{_shared}{default}:node-samples", "{_shared}{default}:node-samples:by-time", "{_shared}{default}:node-samples:by-node",
        "{_shared}{default}:node-samples:node:node%3A1",
    ];

    // The sample as write-node-sample writes it.
    private static async Task NodeSampleAsync(IDatabase db, string prefix)
    {
        await db.HashSetAsync(prefix + NodeSampleKeys[0], _sampleName, _sampleRecord);
        await db.SortedSetAddAsync(prefix + NodeSampleKeys[1], _sampleName, double.Parse(_sampleTime, CultureInfo.InvariantCulture));
        await db.SortedSetAddAsync(prefix + NodeSampleKeys[2], _sampleNode, double.Parse(_sampleTime, CultureInfo.InvariantCulture));
        await db.SortedSetAddAsync(prefix + NodeSampleKeys[3], _sampleName, double.Parse(_sampleTime, CultureInfo.InvariantCulture));
    }

    private static string[] ApiKeyKeys => ["{_shared}{default}:api-keys", "{_shared}{default}:api-key-names", "{_shared}{default}:api-keys:expiring"];

    private static Task ActiveApiKey(IDatabase db, string prefix) => ApiKeyAsync(db, prefix, _activeRecord, expiring: true);

    // A run-now launch of a job, as RedisText packs it: kind, launch time, job id, no recurring job, job name and launcher.
    private const string _launchRecord = "1:0" + "16:1796193056000000" + "19:0000000000000000001" + "~" + "10:SendReport" + "11:basic:grace";

    private static string[] LaunchKeys => ["{_shared}{default}:launch-sequence", "{_shared}{default}:launches"];

    // Launches 1 to 3, as record-launch writes them.
    private static async Task ThreeLaunches(IDatabase db, string prefix)
    {
        await db.StringSetAsync(prefix + LaunchKeys[0], "3");
        for (var id = 1; id <= 3; id++)
        {
            await db.SortedSetAddAsync(prefix + LaunchKeys[1], $"{id}:{_launchRecord}", id);
        }
    }

    // The key ci under KeyHash1, as create-api-key writes it, with the record given.
    private static async Task ApiKeyAsync(IDatabase db, string prefix, string record, bool expiring)
    {
        await db.HashSetAsync(prefix + ApiKeyKeys[0], _keyHash1, record);
        await db.HashSetAsync(prefix + ApiKeyKeys[1], "ci", _keyHash1);
        if (expiring)
        {
            await db.SortedSetAddAsync(prefix + ApiKeyKeys[2], _keyHash1, double.Parse(_expiry, CultureInfo.InvariantCulture));
        }
    }

    private const string _leaseToken = "0000000000000000001";

    private const string _generation = "{_shared}{default}:generation";

    private const string _reset = "{_shared}{default}:reset";

    // The data a set-up makes, with the generation marker at 5, unflagged.
    private static Func<IDatabase, string, Task> Marked(Func<IDatabase, string, Task> setUp) => async (db, p) =>
    {
        await setUp(db, p);
        await db.HashSetAsync(p + _generation, [new("marker", "5"), new("last-reset", "5")]);
    };

    // The generation part's arguments after the given keys: the KEYS positions of the generation hash and the reset
    // record, the last marker value seen and the worker flag.
    private static RedisValue[] Seen(string[] keys, string lastSeen = "", string worker = "") =>
        [(keys.Length + 1).ToString(CultureInfo.InvariantCulture), (keys.Length + 2).ToString(CultureInfo.InvariantCulture), lastSeen, worker];

    private static string[] NotificationKeys =>
    [
        "{_shared}:notifications", "{_shared}:notification-deliveries", "{_shared}:notification-delivery-ids", "{_shared}:notification-deliveries:pending",
        "{_shared}:notification-deliveries:sent", "{_shared}:notification-deliveries:suppressed", "{_shared}:notification-deliveries:failed",
        "{_shared}:notification-due", "{_shared}:notification-tests", "{_shared}:notification-subject-cooldowns", "{_shared}:notification-subject-cooldown-ends",
        "{_shared}:notification-rule-cooldowns", "{_shared}:notification-rule-cooldown-ends", "{_shared}:notification-rules",
    ];

    // The notification lease held by node1 under LeaseToken, far into the future.
    private static Task HeldLease(IDatabase db, string prefix) =>
        db.HashSetAsync(prefix + "{_shared}:notifications", [new("token", _leaseToken), new("node", "node1"), new("expires", "9007199254740000"), new("tokens", "1")]);

    private const string _afterFrom = "16:1796193056000000" + "5:node1" + "2:13" + "~~~";

    private static string[] RecreateKeys =>
    [
        _job1, _job1 + ":history", _job1 + ":entries", "{_shared}{default}:leases", "{_shared}{default}:state:processing", "{_shared}{default}:queue:mail:working:node1",
        "{_shared}:running", "{_shared}{default}:long-running", "{_shared}{default}:queues", "{_shared}{default}:jobs", "{_shared}{default}:queue:mail:jobs",
        "{_shared}{default}:name:PlainJob:jobs", "{_shared}{default}:state:awaiting", "{_shared}{default}:state:enqueued", "{_shared}{default}:state:cancelled",
        "{_shared}{default}:finished:cancelled", "{_shared}{default}:enqueued", "{_shared}{default}:batches:finished", "{_shared}{default}:queues:by-name",
    ];

    // The 'run' call of Job1 as its claim read it under marker 5, its lease far ahead: no key, no occurrence and nothing
    // to cancel; the fields at ARGV[37], the index entries at ARGV[56], the empty resolution block at ARGV[66].
    private static RedisValue[] RecreateArguments =>
    [
        "run", _id1, "5", "5", "", "1", "2", "3", "37", "56", "13",
        "9007199254740000", "60000000", "4", "5", "6", "7", "mail", "0", "8", "node1", "", "9", "0", "0", "0", "", "0", "0", _afterFrom, "66", "19", "0", "0", "0",
        "9", "seq", "1", "name", "PlainJob", "queue", "mail", "priority", "0", "claims", "1", "lease-owner", "node1", "lease-token", _token1,
        "attempt", "1", "max-attempts", "3",
        "3", "10", "jobs", "11", "queue:mail:jobs", "12", "name:PlainJob:jobs", "0", "0", "0",
        "0", "13", "14", "15", "16", "17", "18", "604800", "{_shared}{default}:wake", _prefix, "0", "0",
    ];

    private static string[] OutcomeKeys =>
    [
        _job1, _job1 + ":history", _job1 + ":entries", "{_shared}{default}:state:succeeded", "{_shared}{default}:finished:succeeded",
        "{_shared}{default}:jobs", "{_shared}{default}:queue:mail:jobs", "{_shared}{default}:name:PlainJob:jobs",
    ];

    // The 'outcome' call of Job1's success as its claim read it under marker 5: the fields at ARGV[18], the index entries
    // at ARGV[33].
    private static RedisValue[] OutcomeArguments =>
    [
        "outcome", _id1, "5", "5", "", "1", "2", "3", "18", "33", "13",
        "3", _middle, "4", "5", "604800",
        "7", "seq", "1", "name", "PlainJob", "queue", "mail", "priority", "0", "claims", "1", "attempt", "1", "max-attempts", "3",
        "3", "6", "jobs", "7", "queue:mail:jobs", "8", "name:PlainJob:jobs", "0", "0", "0",
    ];

    private static string[] CancelKeys =>
    [
        _job1, _job1 + ":history", "{_shared}{default}:scheduled", "{_shared}{default}:retry", _ready, _priorities, "{_shared}{default}:enqueued", "{_shared}{default}:unroutable:PlainJob",
        "{_shared}{default}:state:scheduled", "{_shared}{default}:state:enqueued", "{_shared}{default}:state:failed", "{_shared}{default}:state:awaiting", "{_shared}{default}:state:unroutable",
        "{_shared}{default}:state:cancelled", "{_shared}{default}:finished:cancelled", "{_shared}{default}:cancel-requested", _job1 + ":result", _job1 + ":log",
        "{_shared}{default}:batches:finished", _job1 + ":continuations",
    ];

    private static string[] RequeueKeys =>
    [
        _job1, _job1 + ":history", _job1 + ":result", _job1 + ":log", _ready, _priorities, "{_shared}{default}:enqueued", "{_shared}{default}:state:enqueued",
        "{_shared}{default}:state:succeeded", "{_shared}{default}:state:dead-lettered", "{_shared}{default}:state:cancelled", "{_shared}{default}:finished:succeeded",
        "{_shared}{default}:finished:dead-lettered", "{_shared}{default}:finished:cancelled",
    ];

    private static string[] RemoveKeys =>
    [
        _job1, _job1 + ":history", _job1 + ":entries", _job1 + ":log", _job1 + ":result", _job1 + ":continuations", "{_shared}{default}:scheduled", "{_shared}{default}:retry", _ready,
        _priorities, "{_shared}{default}:enqueued", "{_shared}{default}:unroutable:PlainJob", "{_shared}{default}:state:scheduled", "{_shared}{default}:state:enqueued", "{_shared}{default}:state:processing",
        "{_shared}{default}:state:succeeded", "{_shared}{default}:state:failed", "{_shared}{default}:state:dead-lettered", "{_shared}{default}:state:cancelled", "{_shared}{default}:state:awaiting",
        "{_shared}{default}:state:unroutable", "{_shared}{default}:finished:succeeded", "{_shared}{default}:finished:dead-lettered", "{_shared}{default}:finished:cancelled",
        "{_shared}{default}:cancel-requested", "{_shared}{default}:batches:finished",
    ];

    // The remove-jobs call of Job1 alone, with no continuation or batch to resolve: RemoveKeys, then the entries' sets.
    private static RedisValue[] RemoveArguments(string mode, string before, string[] entries, string[] members, string[] sets)
    {
        RedisValue[] record =
        [
            _id1, "1", "2", "3", "4", "5", "6", "9", "10", "12", "0", "0", "1", "0", "0", "0", "0", entries.Length.ToString(CultureInfo.InvariantCulture),
            .. entries.Select(e => (RedisValue)e), .. members.Select(m => (RedisValue)m), .. sets.Select(s => (RedisValue)s), "0", "0",
        ];
        RedisValue[] header =
        [
            mode, "0", "7", "8", "11", "25", "13", "14", "15", "16", "17", "18", "19", "20", "21", "22", "23", "24", before, before, before, "0", "1", "26",
        ];
        header[1] = (26 + record.Length).ToString(CultureInfo.InvariantCulture);
        return [.. header, .. record, .. Resolution("20", "14", "19", "24", "11", "26", "6")];
    }

    // A resolution block with no continuation or batch and Job1 as its one parent: the KEYS positions of the Awaiting,
    // Enqueued and Cancelled indexes, the finished Cancelled set, the enqueued set, the finished batches and Job1's
    // continuations.
    private static RedisValue[] Resolution(string awaiting, string enqueuedIndex, string cancelled, string finishedCancelled, string enqueued, string batches, string continuations) =>
        ["0", awaiting, enqueuedIndex, cancelled, finishedCancelled, enqueued, batches, "604800", "{_shared}{default}:wake", _prefix, "1", "0", _id1, continuations, "0"];

    // The cancel record of Job1 at ARGV[5], its 18 keys first in KEYS, then the resolution block at ARGV[33].
    private static RedisValue[] CancelArguments =>
    [
        "5", _afterFrom, "35",
        _id1, .. Enumerable.Range(1, 18).Select(k => (RedisValue)k.ToString(CultureInfo.InvariantCulture)), "604800", "0", "0", "1", "0", "0", "0", "0", "0", "0", "0",
        .. Resolution("12", "10", "14", "15", "7", "19", "20"),
    ];

    private static string[] CreateOneKeys =>
    [
        "{_shared}{default}:sequence", _job1, _job1 + ":history", _job1 + ":entries", _job1 + ":continuations", "{_shared}{default}:state:enqueued", _ready, _priorities, "{_shared}{default}:enqueued",
        "{_shared}{default}:queue:mail:jobs", "{_shared}{default}:queues", "{_shared}{default}:queues:by-name",
    ];

    // One enqueued job of "mail" with a further field and an index entry; the register of namespaces at KEYS[registry], or "0".
    private static RedisValue[] CreateOneArguments(string registry) =>
    [
        "0", "1", "2", "1", "", "{_shared}{default}:wake", "0", registry, "default", "0", "13",
        "1", "0", "6", "7", "8", "9", "", "0", "", "0", "i", _middle, "{_shared}{default}:queue:mail:wake", "PlainJob", "mail", "{}", "3", "0", "3000000000",
        "1", "tracestate", "vendor=1", "1", "10", "queue:mail:jobs", "0", "0", "0", "11", "12", "0", "0",
    ];

    private static string[] AddRecurringKeys =>
    [
        .. RecurringKeys, .. OccurrenceKeys, "{_shared}{default}:state:cancelled", "{_shared}{default}:finished:cancelled", "{_shared}{default}:state:awaiting",
        "{_shared}{default}:state:enqueued", "{_shared}{default}:enqueued", "{_shared}{default}:batches:finished", .. RecurringAlertKeys,
        "{_shared}{default}:recurring-jobs:by-name",
    ];

    // An add of "nightly" into an empty namespace; the register of namespaces at KEYS[registry], or "0".
    private static RedisValue[] AddRecurringArguments(string registry, string ids) =>
    [
        "add", "nightly", "default", "1", "2", "3", "4", "5", "0", "", "", "", "", "1", "1796193056000000", "4", "29", "51", "0", registry, "24", "0",
        "2", "state", "0", "next-run", "1796193056000000",
        .. OccurrenceBlock("6", "0", "0", "13", "14", "63"),
        "0", "15", "16", "13", "14", "17", "18", "604800", "{_shared}{default}:wake", _prefix, "0", "0",
        .. AlertBlock("19", ids),
    ];

    private static string[] RecurringKeys =>
        ["{_shared}{default}:recurring:nightly", "{_shared}{default}:recurring", "{_shared}{default}:recurring-jobs", "{_shared}{default}:recurring-version", "{_shared}:recurring-names"];

    private static string[] OccurrenceKeys =>
    [
        "{_shared}{default}:recurring:nightly:occurrences", "{_shared}{default}:recurring:nightly:waiting", "{_shared}{default}:recurring:nightly:active",
        "{_shared}{default}:recurring:nightly:outcome", "{_shared}{default}:recurring-waiting", "{_shared}{default}:occurrence-sequence", "{_shared}{default}:sequence",
    ];

    // The occurrence block of "nightly" with nothing waiting or active: its seven keys from KEYS[first] on, the number of
    // id slots and the KEYS position of the first, and the positions of the Cancelled index and finished set; a missing
    // counter starts from 0.
    private static RedisValue[] OccurrenceBlock(string first, string slots, string firstSlot, string cancelled, string finished, string alerts)
    {
        var k = int.Parse(first, CultureInfo.InvariantCulture);
        return
        [
            "nightly", .. Enumerable.Range(k, 7).Select(i => (RedisValue)i.ToString(CultureInfo.InvariantCulture)), "0", slots, firstSlot, "",
            "{_shared}{default}:wake", _afterFrom, _afterFrom, cancelled, finished, "604800", alerts, "0", "0", "0",
        ];
    }

    // The store-wide keys the recurring scripts log alert events in, after their other keys.
    private static string[] RecurringAlertKeys =>
        ["{_shared}:notifications", "{_shared}:alert-events:starts", "{_shared}:alert-readers:starts", "{_shared}:alert-events:misses", "{_shared}:alert-readers:misses"];

    // The recurring scripts' alert block: the notifications hash at KEYS[first], the namespace, and the four alert keys
    // after it; then the KEYS position of the recurring job's occurrence ids, which the tests put last in KEYS.
    private static RedisValue[] AlertBlock(string first, string ids)
    {
        var k = int.Parse(first, CultureInfo.InvariantCulture);
        return [first, "default", .. Enumerable.Range(k + 1, 4).Select(i => (RedisValue)i.ToString(CultureInfo.InvariantCulture)), ids];
    }

    private const string _occurrenceIds = "{_shared}{default}:recurring:nightly:occurrence-ids";

    private static string[] CountKeys =>
    [
        "{_shared}{default}:state:scheduled", "{_shared}{default}:state:enqueued", "{_shared}{default}:state:processing", "{_shared}{default}:state:succeeded", "{_shared}{default}:state:failed",
        "{_shared}{default}:state:dead-lettered", "{_shared}{default}:state:cancelled", "{_shared}{default}:state:awaiting", "{_shared}{default}:state:unroutable",
        "{_shared}{default}:runs:succeeded", "{_shared}{default}:runs:failed",
    ];

    private static string[] EnqueueKeys =>
        ["{_shared}{default}:state:enqueued", "{_shared}{default}:enqueued", _job1, _job1 + ":history", _ready, _priorities, "{_shared}{default}:scheduled", "{_shared}{default}:state:scheduled"];

    private static RedisValue[] EnqueueArguments =>
        ["1", "2", "1", "{_shared}{default}:wake", "7", _id1, "0", "3", "4", "5", "6", "7", "8", "1", "", "0", "{_shared}{default}:queue:mail:wake", _middle, "0", "0"];

    private static string[] UnroutableKeys =>
        ["{_shared}{default}:nodes", "{_shared}{default}:enqueued", "{_shared}{default}:state:enqueued", "{_shared}{default}:state:unroutable", _job1, _job1 + ":history", _ready, _priorities, "{_shared}{default}:unroutable:PlainJob"];

    private const string _id1 = "0000000000000000001";
    private const string _job1 = "{_shared}{default}:job:" + _id1;
    private const string _id2 = "0000000000000000002";
    private const string _job2 = "{_shared}{default}:job:" + _id2;
    private const string _prefix = "16:1796193056000000" + "5:node1";
    private const string _token1 = _id1 + "-1";
    private const string _ready = "{_shared}{default}:queue:mail:ready:0";
    private const string _priorities = "{_shared}{default}:queue:mail:priorities";
    private const string _middle = "~16:1796193056000000" + "5:node1" + "1:0" + "~~~";

    private static string[] ClaimKeys =>
    [
        "{_shared}:processing", "{_shared}:running", "{_shared}:throttles", "{_shared}{default}:leases", "{_shared}{default}:state:enqueued",
        "{_shared}{default}:state:processing", "{_shared}{default}:enqueued", "{_shared}{default}:long-running", _job1, _job1 + ":history", _ready, _priorities,
        "{_shared}{default}:queue:mail:working:node1",
    ];

    private static string[] EndKeys =>
    [
        "{_shared}{default}:leases", "{_shared}{default}:state:processing", "{_shared}:running", "{_shared}{default}:long-running", "{_shared}{default}:cancel-requested",
        "{_shared}:processing", "{_shared}{default}:state:enqueued", "{_shared}{default}:state:succeeded", "{_shared}{default}:state:failed", "{_shared}{default}:state:dead-lettered",
        "{_shared}{default}:state:cancelled", "{_shared}{default}:finished:succeeded", "{_shared}{default}:finished:dead-lettered", "{_shared}{default}:finished:cancelled",
        "{_shared}{default}:retry", "{_shared}{default}:enqueued", _job1, _job1 + ":history", "{_shared}{default}:queue:mail:working:node1", _job1 + ":result", _job1 + ":log",
        _ready, _priorities, "{_shared}{default}:runs:succeeded", "{_shared}{default}:runs:failed", _job1 + ":entries", "{_shared}{default}:state:awaiting", "{_shared}{default}:batches:finished",
        _job1 + ":continuations", "{_shared}:notifications", "{_shared}:alert-events:dead-letters", "{_shared}:alert-readers:dead-letters",
        "{_shared}:alert-rate-totals", "{_shared}:alert-rate:PlainJob",
    ];

    private static RedisValue[] ClaimArguments(string mode) =>
        [mode, "node1", "60000000", "", _middle, "1", "2", "3", "4", "5", "6", "7", "8", "1", _id1, "mail", "0", "9", "10", "11", "12", "13", "0", "0", "", "", "", "0", "0", "0", "0"];

    private static RedisValue[] EndArguments(string mode, string token) =>
        ["1", "604800", "604800", "2592000", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13", "14", "15", "16", "{_shared}{default}:wake", "{_shared}:controls",
            "24", "25", "64", "79", "29",
            mode, _id1, token, "17", "18", "19", "0", "0", "20", "21", "22", "23", "mail", "0", _middle, "", "", "{_shared}{default}:queue:mail:wake", "node1", "", "26", "1", "0", "0", "0", "0",
            "0", "0", "34", "0", "0", "0", "0", "-", "",
            .. Resolution("27", "7", "11", "14", "16", "28", "29"),
            "30", "default", "31", "32", "33", "1793600000000000"];

    private static async Task EnqueuedJob(IDatabase db, string prefix)
    {
        await db.HashSetAsync(prefix + _job1, [new("seq", "1"), new("state", "1"), new("name", "PlainJob"), new("queue", "mail"), new("priority", "0"), new("enqueued", "1")]);
        await db.ListRightPushAsync(prefix + _ready, _id1);
        await db.SortedSetAddAsync(prefix + _priorities, "0", 0);
        await db.SortedSetAddAsync(prefix + "{_shared}{default}:state:enqueued", _id1, 1);
        await db.SortedSetAddAsync(prefix + "{_shared}{default}:enqueued", _id1, 1);
    }

    private static async Task ProcessingJob(IDatabase db, string prefix)
    {
        await db.HashSetAsync(prefix + _job1,
        [
            new("seq", "1"), new("state", "2"), new("name", "PlainJob"), new("queue", "mail"), new("priority", "0"), new("claims", "1"),
            new("lease-owner", "node1"), new("lease-token", _token1), new("lease-expires", "1796193056000000"), new("attempt", "1"), new("max-attempts", "3"),
        ]);
        await db.ListLeftPushAsync(prefix + "{_shared}{default}:queue:mail:working:node1", _id1);
        await db.SortedSetAddAsync(prefix + "{_shared}{default}:leases", _id1, 1796193056000000);
        await db.SortedSetAddAsync(prefix + "{_shared}{default}:state:processing", _id1, 1);
        await db.HashSetAsync(prefix + "{_shared}:running", "mail", "1");
    }

    private static Task Lock(IDatabase admin, string prefix, string token) =>
        admin.ExecuteAsync("SET", prefix + "{_shared}:migration-lock", token, "PX", "30000");

    /// <summary>
    /// The arguments with the scope's prefix before each channel name, which a case writes after the prefix as it does
    /// its keys: the store passes its scripts whole channel names, and an ACL user may publish only on its prefix's.
    /// </summary>
    private RedisValue[] Prefixed(RedisValue[] arguments) =>
        [.. arguments.Select(a => a.ToString().StartsWith("{_shared}", StringComparison.Ordinal) ? (RedisValue)(Scope.Prefix + a) : a)];

    // On a Cluster the TIME goes to the owner of the store's slot, as the store's does, where the scripts run.
    private static async Task<long> TimeAsync(IConnectionMultiplexer multiplexer)
    {
        var parts = (RedisResult[])(await multiplexer.GetServer((RedisKey)"{_shared}", flags: CommandFlags.DemandMaster).ExecuteAsync("TIME"))!;
        return (long.Parse((string)parts[0]!, CultureInfo.InvariantCulture) * 1_000_000) + long.Parse((string)parts[1]!, CultureInfo.InvariantCulture);
    }

    private async Task<int> TimesDuringAsync(Func<Task> call)
    {
        var before = (await Scope.RecordedAsync()).Count;
        await call();
        return (await Scope.RecordedAsync()).Skip(before).Count(l => l.Command == "TIME");
    }

    private async Task ClearAsync()
    {
        foreach (var key in await Scope.KeysAsync())
        {
            await Server.AdminDatabase.KeyDeleteAsync(key);
        }
    }

    /// <summary>Every key under the prefix with its type, its whole value and whether it expires.</summary>
    private async Task<IReadOnlyList<string>> SnapshotAsync()
    {
        var admin = Server.AdminDatabase;
        var snapshot = new List<string>();
        foreach (var key in (await Scope.KeysAsync()).Order(StringComparer.Ordinal))
        {
            var type = await admin.KeyTypeAsync(key);
            var value = type switch
            {
                RedisType.String => (string?)await admin.StringGetAsync(key),
                RedisType.Hash => string.Join(',', (await admin.HashGetAllAsync(key)).OrderBy(e => (string?)e.Name, StringComparer.Ordinal).Select(e => $"{e.Name}={e.Value}")),
                RedisType.List => string.Join(',', await admin.ListRangeAsync(key)),
                RedisType.Set => string.Join(',', (await admin.SetMembersAsync(key)).Select(m => (string?)m).Order(StringComparer.Ordinal)),
                RedisType.SortedSet => string.Join(',', (await admin.SortedSetRangeByRankWithScoresAsync(key)).Select(e => $"{e.Element}:{e.Score.ToString(CultureInfo.InvariantCulture)}")),
                _ => type.ToString(),
            };
            var expires = await admin.KeyTimeToLiveAsync(key) is not null;
            snapshot.Add($"{key} {type} {value} {(expires ? "expires" : "kept")}");
        }

        return snapshot;
    }
}
