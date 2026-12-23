using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Performance;

/// <summary>
/// A worker node on Redis with the same 10 jobs in flight and 100 or 10,000 jobs stored: once as finished history within
/// retention and once as a backlog of enqueued jobs, each in a namespace of its own under one prefix. Memory is this
/// process's GC heap after full blocking compacting collections, the median of several samples once the node holds its
/// jobs and its duties, heartbeats and lease renewals have run; a first run warms the process up and is not compared.
/// The history is cloned from a job the store wrote, by a script on the admin connection.
/// </summary>
/// <remarks>
/// The node runs in the test process, so the class runs alone, with no other test. It is no <see cref="RedisTest"/>:
/// the server's recording of a whole run would be on the heap it measures, so it drops what it recorded before each
/// sample by closing an empty scope, and removes its keys itself.
/// </remarks>
[Collection(ServerWideTests.Name)]
public sealed class MemoryFootprintTests(RedisServer server)
{
    private const int _inFlight = 10;
    private const int _stored = 10_000;
    private const int _baseline = 100;
    private const int _samples = 5;
    private const string _job = "TokenJob";

    // Far below what memory proportional to stored jobs costs (9,900 more jobs at even 100 bytes each is ~1 MB), and
    // above the spread of an in-process heap between runs.
    private const long _tolerance = 768 * 1024;

    // Copies a template job into ARGV[4] more under the next sequence numbers, with its hash, history and entries, and
    // lists each copy where the template is listed: by sequence in the sets of ARGV[6], by the time in ARGV[8] in the
    // sets of ARGV[7], as its first run in the set of ARGV[9], and at the tail of the ready list ARGV[10].
    // ARGV[1] the namespace's key start, ARGV[2] the template's id, ARGV[3] the first sequence number, ARGV[5] the ids'
    // suffix; the key lists are separated by spaces, and ARGV[9] and ARGV[10] may be empty.
    private const string _clone = """
        local function split(text)
          local parts = {}
          for part in string.gmatch(text, '%S+') do
            parts[#parts + 1] = part
          end
          return parts
        end
        local start = ARGV[1]
        local template = start .. 'job:' .. ARGV[2]
        local hash = redis.call('HGETALL', template)
        local history = redis.call('LRANGE', template .. ':history', 0, -1)
        local entries = redis.call('SMEMBERS', template .. ':entries')
        local bySequence = split(ARGV[6])
        local byTime = split(ARGV[7])
        for i = 0, tonumber(ARGV[4]) - 1 do
          local seq = tonumber(ARGV[3]) + i
          local id = string.format('%019d', seq) .. ARGV[5]
          local key = start .. 'job:' .. id
          local fields = {}
          for f = 1, #hash, 2 do
            fields[#fields + 1] = hash[f]
            fields[#fields + 1] = hash[f] == 'seq' and tostring(seq) or hash[f + 1]
          end
          redis.call('HSET', key, unpack(fields))
          redis.call('RPUSH', key .. ':history', unpack(history))
          redis.call('SADD', key .. ':entries', unpack(entries))
          for _, set in ipairs(bySequence) do
            redis.call('ZADD', set, seq, id)
          end
          for _, set in ipairs(byTime) do
            redis.call('ZADD', set, ARGV[8], id)
          end
          if ARGV[9] ~= '' then
            redis.call('ZADD', ARGV[9], ARGV[8], id .. '-1')
          end
          if ARGV[10] ~= '' then
            redis.call('RPUSH', ARGV[10], id)
          end
        end
        return 1
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-13")]
    public async Task ANodesHeap_DoesNotGrowWithTheJobsStored_OnlyWithTheJobsInFlight()
    {
        var prefix = $"bt-{Guid.NewGuid():N}:";
        try
        {
            await SeedAsync(prefix, "baseline", enqueued: _inFlight, succeeded: _baseline);
            await SeedAsync(prefix, "history", enqueued: _inFlight, succeeded: _stored);
            await SeedAsync(prefix, "backlog", enqueued: _stored, succeeded: 0);

            await RunAsync(prefix, "baseline", "warm-up");
            var baseline = await RunAsync(prefix, "baseline", $"baseline: {_inFlight} enqueued + {_baseline} succeeded");
            var history = await RunAsync(prefix, "history", $"history: {_inFlight} enqueued + {_stored} succeeded");
            var backlog = await RunAsync(prefix, "backlog", $"backlog: {_stored} enqueued");

            var measured = FormattableString.Invariant(
                $"history - baseline: {Kb(history - baseline)}; backlog - baseline: {Kb(backlog - baseline)}; tolerance {Kb(_tolerance)}");
            Report(measured);
            history.Should().BeLessThanOrEqualTo(baseline + _tolerance, $"finished jobs within retention take no memory in the node ({measured})");
            backlog.Should().BeLessThanOrEqualTo(baseline + _tolerance, $"enqueued jobs waiting in the store take no memory in the node ({measured})");
        }
        finally
        {
            var keys = new List<RedisKey>();
            await foreach (var key in server.AdminServer.KeysAsync(0, prefix + "*", pageSize: 1000))
            {
                keys.Add(key);
            }

            foreach (var chunk in keys.Chunk(1000))
            {
                await server.AdminDatabase.KeyDeleteAsync(chunk);
            }

            await DropRecordingAsync();
        }
    }

    /// <summary>Runs a worker node on the namespace until it holds its jobs; returns the median of its heap samples, in bytes.</summary>
    private async Task<long> RunAsync(string prefix, string namespaceName, string shape)
    {
        var keys = new RedisKeys(prefix, namespaceName);
        await MarkAsync(keys);
        await using var node = RedisHost.Create(
            b => b.UseRedis(server.ConnectionString, o => o.KeyPrefix = prefix).AddWorker().AddJob<TokenJob, TokenJobHandler>(),
            new Dictionary<string, string?>
            {
                ["Bellhop:Namespace"] = namespaceName,
                ["Bellhop:Worker:Concurrency"] = _inFlight.ToString(CultureInfo.InvariantCulture),
                ["Bellhop:ShutdownTimeout"] = "00:00:01",
            });
        using var ticking = new CancellationTokenSource();
        try
        {
            await node.StartAsync();
            await Polling.UntilAsync(
                async () =>
                {
                    node.Clock.Advance(TimeSpan.FromSeconds(1));
                    return await server.AdminDatabase.SortedSetLengthAsync(keys.State(JobState.Processing)) == _inFlight;
                },
                $"the node holds {_inFlight} jobs",
                TimeSpan.FromSeconds(60));

            // Steady state: heartbeats, lease renewals and every duty have run with the jobs stored.
            for (var i = 0; i < 60; i++)
            {
                node.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(20, Ct);
            }

            var samples = new List<long>();
            for (var i = 0; i < _samples; i++)
            {
                node.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(100, Ct);
                await DropRecordingAsync();
                samples.Add(Heap());
            }

            (await server.AdminDatabase.SortedSetLengthAsync(keys.State(JobState.Processing))).Should().Be(_inFlight, "the node held its jobs for the whole run");
            samples.Sort();
            Report($"{shape}: heap median {Kb(samples[_samples / 2])}, spread {Kb(samples[^1] - samples[0])} ({string.Join(", ", samples.Select(Kb))}).");
            return samples[_samples / 2];
        }
        finally
        {
            // The node's drain waits on its clock: keep it moving until the node has stopped.
            _ = TickAsync(node.Clock, ticking.Token);
            await node.DisposeAsync();
            await ticking.CancelAsync();
        }
    }

    /// <summary>
    /// Writes one job through the store and clones it: succeeded jobs created earlier, inside retention, then the jobs
    /// to hold; or a backlog of enqueued jobs, in enqueue order.
    /// </summary>
    private async Task SeedAsync(string prefix, string namespaceName, int enqueued, int succeeded)
    {
        await using var store = new RedisJobStore(
            new RedisConnection(server.ConnectionString), new RedisStoreOptions { KeyPrefix = prefix }, new FakeTimeProvider(), NullLoggerFactory.Instance, namespaceName);
        var keys = store.Keys;
        await MarkAsync(keys);
        var template = new NewJob(_job, "{}", "default");
        string[] indexes = [keys.AllJobs.ToString(), keys.Namespace(RedisKeys.QueueJobsEntry("default")).ToString(), keys.Namespace(RedisKeys.NameJobsEntry(_job)).ToString()];
        var suffix = namespaceName == StoreNamespace.Default ? "" : "-" + namespaceName;
        var cloned = 0;
        if (succeeded > 0)
        {
            var id = (await store.CreateJobAsync(template, "seeder", Ct)).JobId;
            var claim = (await store.ClaimJobByIdAsync(id, "seeder", TimeSpan.FromMinutes(1), Ct)).Claimed!;
            (await store.EndRunAsync(id, claim.LeaseToken, "seeder", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            var finishedAt = (await server.AdminDatabase.SortedSetScoreAsync(keys.Finished(JobState.Succeeded), id.Value))!.Value;
            await CloneAsync(keys, id.Value, 2, succeeded - 1, suffix, [.. indexes, keys.State(JobState.Succeeded).ToString()], [keys.Finished(JobState.Succeeded).ToString()], finishedAt, keys.SucceededRuns.ToString(), "");
            cloned = succeeded;
        }

        if (succeeded == 0)
        {
            var id = (await store.CreateJobAsync(template, "seeder", Ct)).JobId;
            var enqueuedAt = (await server.AdminDatabase.SortedSetScoreAsync(keys.Enqueued, id.Value))!.Value;
            await CloneAsync(keys, id.Value, 2, enqueued - 1, suffix, [.. indexes, keys.State(JobState.Enqueued).ToString()], [keys.Enqueued.ToString()], enqueuedAt, "", keys.Ready("default", 0).ToString());
            (await server.AdminDatabase.ListLengthAsync(keys.Ready("default", 0))).Should().Be(enqueued);
            return;
        }

        await server.AdminDatabase.StringSetAsync(keys.Sequence, cloned);
        await store.CreateJobsAsync([.. Enumerable.Range(0, enqueued).Select(_ => template)], "seeder", Ct);
        (await server.AdminDatabase.SortedSetLengthAsync(keys.AllJobs)).Should().Be(succeeded + enqueued);
    }

    /// <summary>Writes the generation marker a finished reconciliation leaves, so the namespace's stores claim at once.</summary>
    private async Task MarkAsync(RedisKeys keys)
    {
        var marker = (RedisValue)(await server.ServerMicrosecondsAsync()).ToString(CultureInfo.InvariantCulture);
        await server.AdminDatabase.HashSetAsync(keys.Generation, [new("marker", marker), new("last-reset", marker)]);
    }

    // The script names the keys it reads and the sets it adds to as KEYS, so a Cluster runs it on the owner of the
    // store's slot, where the clones it writes belong too.
    private Task CloneAsync(
        RedisKeys keys, string template, long first, int count, string suffix, string[] bySequence, string[] byTime, double time, string runs, string ready) =>
        server.AdminDatabase.ScriptEvaluateAsync(
            _clone,
            keys:
            [
                keys.Job(template), keys.History(template), keys.Entries(template),
                .. bySequence.Concat(byTime).Append(runs).Append(ready).Where(k => k.Length > 0).Select(k => (RedisKey)k),
            ],
            values:
            [
                keys.Namespace("").ToString(), template, first, count, suffix, string.Join(' ', bySequence), string.Join(' ', byTime),
                ((long)time).ToString(CultureInfo.InvariantCulture), runs, ready,
            ]);

    /// <summary>Drops every line the server's recording holds, by closing an empty scope while no other is open.</summary>
    private async Task DropRecordingAsync() => await (await RedisTestScope.CreateAsync(server)).DisposeAsync();

    private static long Heap()
    {
        for (var i = 0; i < 2; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static async Task TickAsync(FakeTimeProvider clock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            try
            {
                await Task.Delay(20, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static string Kb(long bytes) => FormattableString.Invariant($"{bytes / 1024.0:F1} KB");

    private static void Report(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}
