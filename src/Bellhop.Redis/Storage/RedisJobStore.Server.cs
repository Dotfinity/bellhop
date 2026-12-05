using System.Globalization;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Server;
using Bellhop.Storage;

namespace Bellhop.Redis.Storage;

/// <summary>The server the store runs on, for the startup summary and the health check.</summary>
internal sealed partial class RedisJobStore
{
    /// <summary>The health data's persistence mode: "aof", "snapshot-or-none" or "unknown".</summary>
    internal const string PersistenceKey = "redis.persistence";

    /// <summary>The health data's used_memory, in bytes, when INFO gives it.</summary>
    internal const string UsedMemoryKey = "redis.used_memory";

    /// <summary>The health data's maxmemory, in bytes, 0 for no limit, when INFO gives it.</summary>
    internal const string MaxMemoryKey = "redis.maxmemory";

    /// <summary>The health data's time of the recorded reset no operator has acknowledged yet, in ISO 8601, when there is one.</summary>
    internal const string UnacknowledgedResetKey = "redis.unacknowledged_reset";

    /// <inheritdoc/>
    /// <remarks>The family and version the last passing check found, such as "Valkey 8.1.4"; null before the first.</remarks>
    public string? DescribeServer() => _readiness.Server?.Describe();

    /// <inheritdoc/>
    /// <remarks>
    /// One INFO, through the gate, to the server the store checked, so the values are those of the primary the store is
    /// connected to now, read after its last connection was checked; CONFIG GET appendonly when INFO has no aof_enabled.
    /// Degraded when the server sets a maxmemory and its used_memory is above
    /// <see cref="RedisStoreOptions.MemoryDegradedShare"/> of it; while the store is reconciling after a reset or on a
    /// new server, as claims are paused then; and while the namespace's reset record holds a reset no operator has
    /// acknowledged, on every node that uses the store, worker or not. Every reason that holds is given.
    /// </remarks>
    public async Task<StoreServerReading> ReadServerAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var server = await _readiness.GetServerAsync(ct).ConfigureAwait(false);
        var info = await RedisServerProbe.ReadInfoAsync(server).ConfigureAwait(false);
        var aof = await RedisServerProbe.ReadAofAsync(server, info).ConfigureAwait(false);
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [PersistenceKey] = aof switch
            {
                true => "aof",
                false => "snapshot-or-none",
                null => "unknown",
            },
        };

        var used = Bytes(info, "used_memory");
        var max = Bytes(info, "maxmemory");
        if (used is not null)
        {
            data[UsedMemoryKey] = used.Value;
        }

        if (max is not null)
        {
            data[MaxMemoryKey] = max.Value;
        }

        // A maxmemory of 0 sets no limit, so there is no share to pass.
        string? degraded = null;
        if (used is { } usedBytes && max is { } maxBytes && maxBytes > 0 && usedBytes > _memoryDegradedShare * maxBytes)
        {
            degraded =
                $"the Redis server uses {Text(usedBytes)} bytes of memory, above {(_memoryDegradedShare * 100).ToString("0.##", CultureInfo.InvariantCulture)}% " +
                $"of its maxmemory of {Text(maxBytes)} bytes ({nameof(RedisStoreOptions)}.{nameof(RedisStoreOptions.MemoryDegradedShare)}); " +
                "at maxmemory it refuses writes or evicts keys";
        }

        if (_readiness.State == RedisStoreState.Reconciling)
        {
            const string reconciling = "the Redis store is reconciling after a reset or on a new server: claims and recurring " +
                "occurrences are paused until it ends";
            degraded = degraded is null ? reconciling : $"{degraded}; {reconciling}";
        }

        if (await ReadResetAsync(ct).ConfigureAwait(false) is { Acknowledged: false } reset)
        {
            var resetAt = reset.ResetAt.ToString("O", CultureInfo.InvariantCulture);
            data[UnacknowledgedResetKey] = resetAt;
            var unacknowledged = $"the Redis store in the namespace {_namespace} was reset at {resetAt} and no operator has acknowledged it on " +
                "the dashboard: runtime-defined recurring jobs, the maintenance pause, queue pauses, runtime throttle limits and " +
                "recurring-job pauses may have been lost";
            degraded = degraded is null ? unacknowledged : $"{degraded}; {unacknowledged}";
        }

        return new StoreServerReading(data, degraded);
    }

    /// <inheritdoc/>
    public void NodeRunning() => _readiness.NodeRunning();

    private static long? Bytes(IReadOnlyDictionary<string, string> info, string field) =>
        long.TryParse(RedisServerProbe.Field(info, field), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
