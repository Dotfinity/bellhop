using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The Redis store under the conformance suite: a store under the scope's prefix, migrated when it is created, with other
/// nodes and namespaces on the same prefix. Time passes through the scope's offset, which every store of the scope adds
/// to the server's clock. The writes no store member makes go through the server's admin connection, which the recording
/// checks leave out as no store's; the stores are the scope's to dispose. The stores' clock is the system's: it paces
/// only their waits for the migration lock, which nodes that migrate at once take turns at.
/// </summary>
/// <remarks>
/// The stores run with a StaleNodeAge of a day. The suite reads a node's record, live or lost, minutes after its last
/// heartbeat, as GetNodesAsync's contract says; on Redis a registration goes, and reads leave it out, once it is
/// StaleNodeAge old (60 seconds by default), so that the nodes it counts are the running ones; a day keeps every node a
/// check writes for the check's whole run.
/// </remarks>
internal sealed class RedisConformanceStore : ConformanceStore
{
    // Moves an enqueued job out of its ready list and the enqueued set into another state, keeping the indexes right.
    // KEYS: the job hash, its ready list, the queue's priorities, the enqueued set, the Enqueued index, the new state's
    // index, the Unroutable set of its name. ARGV: the id, its priority, its sequence number, the new state.
    private const string _moveOutOfEnqueued = """
        redis.call('LREM', KEYS[2], 1, ARGV[1])
        if redis.call('LLEN', KEYS[2]) == 0 then
          redis.call('ZREM', KEYS[3], ARGV[2])
        end
        redis.call('ZREM', KEYS[4], ARGV[1])
        redis.call('ZREM', KEYS[5], ARGV[1])
        redis.call('ZADD', KEYS[6], ARGV[3], ARGV[1])
        if ARGV[4] == '8' then
          redis.call('ZADD', KEYS[7], ARGV[3], ARGV[1])
        end
        redis.call('HSET', KEYS[1], 'state', ARGV[4])
        return 1
        """;

    private static readonly TimeSpan _staleNodeAge = TimeSpan.FromDays(1);

    private readonly RedisTestScope _scope;
    private readonly RedisJobStore _store;
    private readonly bool _ownsScope;

    private RedisConformanceStore(RedisTestScope scope, RedisJobStore store, bool ownsScope)
    {
        _scope = scope;
        _store = store;
        _ownsScope = ownsScope;
    }

    public override IJobStore Store => _store;

    /// <summary>The store keeps times in whole microseconds.</summary>
    public override TimeSpan TimeResolution => TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond);

    private IDatabase Admin => _scope.Server.AdminDatabase;

    /// <summary>A store in the test's scope, which the test disposes.</summary>
    public static async Task<RedisConformanceStore> CreateAsync(RedisTestScope scope)
    {
        var store = scope.CreateStore(clock: TimeProvider.System, staleNodeAge: _staleNodeAge);
        await store.MigrateAsync(TestContext.Current.CancellationToken);
        return new RedisConformanceStore(scope, store, ownsScope: false);
    }

    /// <summary>
    /// A store in a scope of its own, for a suite class that is no <see cref="RedisTest"/>: disposing the store disposes
    /// the scope, which checks the recorded commands and the keys, and removes them.
    /// </summary>
    public static async Task<RedisConformanceStore> CreateAsync(RedisServer server)
    {
        var scope = await RedisTestScope.CreateAsync(server);
        try
        {
            var store = scope.CreateStore(clock: TimeProvider.System, staleNodeAge: _staleNodeAge);
            await store.MigrateAsync(TestContext.Current.CancellationToken);
            return new RedisConformanceStore(scope, store, ownsScope: true);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    public override Task<IJobStore> OpenNodeAsync(CancellationToken ct) => Task.FromResult<IJobStore>(_scope.CreateStore(clock: TimeProvider.System, staleNodeAge: _staleNodeAge));

    public override async Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct)
    {
        await _scope.SeedGenerationAsync(namespaceName);
        return _scope.CreateStore(namespaceName, TimeProvider.System, staleNodeAge: _staleNodeAge);
    }

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct)
    {
        _scope.PassTime(time);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Moves an enqueued job into <see cref="JobState.Unroutable"/> or <see cref="JobState.Awaiting"/>, the states the
    /// contract names; the job keeps no lease, run, retry time or finish time, so no other state would be whole.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="state"/> is neither of the two.</exception>
    public override async Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct)
    {
        if (state is not (JobState.Unroutable or JobState.Awaiting))
        {
            throw new ArgumentOutOfRangeException(
                nameof(state), state, $"The Redis conformance store moves a job only into Unroutable or Awaiting, not {state}.");
        }

        var keys = _store.Keys;
        var job = keys.Job(id);
        var fields = await Admin.HashGetAsync(job, [RedisJobFields.State, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.Name, RedisJobFields.Sequence]);
        if ((string?)fields[0] != ((int)JobState.Enqueued).ToString(CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"Job {id} is not an enqueued job of the default namespace.");
        }

        var (queue, priority, name, sequence) = ((string)fields[1]!, (string)fields[2]!, (string)fields[3]!, (string)fields[4]!);
        await Admin.ScriptEvaluateAsync(
            _moveOutOfEnqueued,
            [job, keys.Ready(queue, int.Parse(priority, CultureInfo.InvariantCulture)), keys.Priorities(queue), keys.Enqueued,
                keys.State(JobState.Enqueued), keys.State(state), keys.Unroutable(name)],
            [id.Value, priority, sequence, ((int)state).ToString(CultureInfo.InvariantCulture)]);
    }

    public override async Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct)
    {
        if (!await Admin.HashExistsAsync(_store.Keys.Job(id), RedisJobFields.CreatedAt))
        {
            throw new InvalidOperationException($"The store has no job {id} in the default namespace.");
        }

        await Admin.HashSetAsync(_store.Keys.Job(id), RedisJobFields.CreatedAt, RedisText.Integer(RedisText.Microseconds(createdAt)));
    }

    /// <summary>
    /// Deletes the name's occurrences hash with its waiting and active sets, and takes the name out of those with a
    /// waiting occurrence; the jobs keep their occurrence ids, which then name no stored occurrence.
    /// </summary>
    public override async Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct)
    {
        var keys = _store.Keys;
        await Admin.KeyDeleteAsync([keys.Occurrences(recurringName), keys.WaitingOccurrences(recurringName), keys.ActiveOccurrences(recurringName)]);
        await Admin.SetRemoveAsync(keys.RecurringWaiting, recurringName);
    }

    /// <summary>Every job hash of the default namespace, found by the keys under the prefix and read in sequence order.</summary>
    public override async Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        var start = _store.Keys.Namespace("job:").ToString();
        var jobs = new List<(long Sequence, JobInfo Job)>();
        foreach (var key in await _scope.KeysAsync())
        {
            if (!key.StartsWith(start, StringComparison.Ordinal) || key.IndexOf(':', start.Length) >= 0)
            {
                continue;
            }

            var record = RedisJobRecord.From(key[start.Length..], await Admin.HashGetAllAsync(key));
            if (record is not null)
            {
                jobs.Add((record.IntegerOf(RedisJobFields.Sequence)!.Value, record.ToJobInfo()));
            }
        }

        return [.. jobs.OrderBy(j => j.Sequence).Select(j => j.Job)];
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_ownsScope)
        {
            await _scope.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}
