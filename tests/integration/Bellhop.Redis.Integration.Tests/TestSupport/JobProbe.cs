using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Reads, through the server's admin connection, what a namespace keeps of its jobs: how long each key of a job has to
/// live, and which lifecycle structures and indexes list it, against what its state calls for. Each read of one job is
/// one script, so it sees one moment of the server; the admin connection is no store's, so the recording checks leave it
/// out.
/// </summary>
/// <param name="server">The server.</param>
/// <param name="keys">The namespace's key names.</param>
/// <param name="queues">Every queue the test's jobs use.</param>
/// <param name="priorities">Every priority they use.</param>
/// <param name="nodes">Every node that claims them.</param>
/// <param name="names">Every job name they have.</param>
internal sealed class JobProbe(
    RedisServer server, RedisKeys keys, IReadOnlyList<string> queues, IReadOnlyList<int> priorities, IReadOnlyList<string> nodes, IReadOnlyList<string> names)
{
    // The PTTL of each key: -2 when it does not exist, -1 when it has no expiry.
    private const string _readTtls = """
        local ttls = {}
        for i = 1, #KEYS do
          ttls[i] = redis.call('PTTL', KEYS[i])
        end
        return ttls
        """;

    // Whether each key lists the id in ARGV[1]: a list by LPOS, a sorted set by ZSCORE, as ARGV[i + 1] says.
    private const string _readPlaces = """
        local found = {}
        for i = 1, #KEYS do
          local hit
          if ARGV[i + 1] == 'l' then
            hit = redis.call('LPOS', KEYS[i], ARGV[1])
          else
            hit = redis.call('ZSCORE', KEYS[i], ARGV[1])
          end
          found[i] = hit and 1 or 0
        end
        return found
        """;

    private static readonly JobState[] _finishedStates = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    private IDatabase Admin => server.AdminDatabase;

    /// <summary>The PTTL, in milliseconds, of the job's hash, history, log and result: -2 for a key that does not exist, -1 for one with no expiry.</summary>
    public async Task<JobTtls> TtlsAsync(string id)
    {
        var ttls = (long[])(await Admin.ScriptEvaluateAsync(_readTtls, [keys.Job(id), keys.History(id), keys.Log(id), keys.Result(id)]))!;
        return new JobTtls(ttls[0], ttls[1], ttls[2], ttls[3]);
    }

    /// <summary>The job as its hash holds it, or null when it has none.</summary>
    public async Task<JobInfo?> JobAsync(string id) => RedisJobRecord.From(id, await Admin.HashGetAllAsync(keys.Job(id)))?.ToJobInfo();

    /// <summary>The ids of every job the namespace has a hash or an index entry of.</summary>
    public async Task<IReadOnlyList<string>> JobIdsAsync()
    {
        var start = keys.Namespace("job:").ToString();
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        await foreach (var key in server.AdminServer.KeysAsync(0, start + "*", pageSize: 500))
        {
            var rest = key.ToString()[start.Length..];
            if (!rest.Contains(':', StringComparison.Ordinal))
            {
                ids.Add(rest);
            }
        }

        foreach (var id in await Admin.SortedSetRangeByRankAsync(keys.AllJobs))
        {
            ids.Add((string)id!);
        }

        return [.. ids];
    }

    /// <summary>The structures that list the job, each by its key after the namespace's tag.</summary>
    public async Task<IReadOnlyList<string>> PlacesAsync(string id)
    {
        var places = Places();
        var found = (long[])(await Admin.ScriptEvaluateAsync(
            _readPlaces, [.. places.Select(p => p.Key)], [id, .. places.Select(p => (RedisValue)(p.IsList ? "l" : "z"))]))!;
        return [.. places.Where((_, i) => found[i] == 1).Select(p => Rest(p.Key))];
    }

    /// <summary>The structures a job in its state is listed in, and no others: none for a job with no hash.</summary>
    public IReadOnlyList<string> Expected(JobInfo? job)
    {
        if (job is null)
        {
            return [];
        }

        var expected = new List<RedisKey> { keys.AllJobs, keys.State(job.State), keys.Namespace(RedisKeys.QueueJobsEntry(job.Queue)), keys.Namespace(RedisKeys.NameJobsEntry(job.Name)) };
        switch (job.State)
        {
            case JobState.Scheduled:
                expected.Add(keys.Scheduled);
                break;
            case JobState.Enqueued:
                expected.Add(keys.Ready(job.Queue, job.Priority));
                expected.Add(keys.Enqueued);
                break;
            case JobState.Processing:
                expected.Add(keys.Working(job.Queue, job.LeaseOwner!));
                expected.Add(keys.Leases);
                if (job.CancellationRequested)
                {
                    expected.Add(keys.CancelRequested);
                }

                break;
            case JobState.Failed:
                expected.Add(keys.Retry);
                break;
            case JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled:
                expected.Add(keys.Finished(job.State));
                break;
            case JobState.Unroutable:
                expected.Add(keys.Unroutable(job.Name));
                break;
        }

        return [.. expected.Select(Rest).Order(StringComparer.Ordinal)];
    }

    /// <summary>What is wrong with where the job is listed, against its state; empty when nothing is.</summary>
    public async Task<IReadOnlyList<string>> ViolationsAsync(string id)
    {
        var job = await JobAsync(id);
        var expected = Expected(job);
        var actual = (await PlacesAsync(id)).Order(StringComparer.Ordinal).ToList();
        if (expected.SequenceEqual(actual, StringComparer.Ordinal))
        {
            return [];
        }

        var what = job is null ? "has no hash" : $"is {job.State}";
        return [$"Job {id} {what} but is listed in [{string.Join(", ", actual)}]; its state calls for [{string.Join(", ", expected)}]."];
    }

    private List<(RedisKey Key, bool IsList)> Places()
    {
        var places = new List<(RedisKey, bool)>();
        foreach (var queue in queues)
        {
            places.AddRange(priorities.Select(p => (keys.Ready(queue, p), true)));
            places.AddRange(nodes.Select(n => (keys.Working(queue, n), true)));
            places.Add((keys.Namespace(RedisKeys.QueueJobsEntry(queue)), false));
        }

        places.AddRange(names.Select(n => (keys.Namespace(RedisKeys.NameJobsEntry(n)), false)));
        places.AddRange(names.Select(n => (keys.Unroutable(n), false)));
        places.AddRange(Enum.GetValues<JobState>().Select(s => (keys.State(s), false)));
        places.AddRange(_finishedStates.Select(s => (keys.Finished(s), false)));
        places.AddRange(new[] { keys.Scheduled, keys.Retry, keys.Leases, keys.Enqueued, keys.CancelRequested, keys.AllJobs }.Select(k => (k, false)));
        return places;
    }

    private string Rest(RedisKey key) => key.ToString()[keys.Namespace("").ToString().Length..];
}
