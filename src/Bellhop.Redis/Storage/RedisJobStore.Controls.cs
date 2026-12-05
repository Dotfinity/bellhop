using System.Globalization;
using Bellhop.Queues;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using Bellhop.Throttling;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The processing controls and throttles every namespace shares, kept in two store-wide hashes.
internal sealed partial class RedisJobStore
{
    /// <inheritdoc/>
    public async Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct)
    {
        RequireIdentifier(queue, NewJob.MaxQueueLength, "queue", nameof(queue));
        ct.ThrowIfCancellationRequested();
        return await SetControlAsync(ControlFields.Paused(queue), paused ? "1" : "", "pause", ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct)
    {
        RequireIdentifier(queue, NewJob.MaxQueueLength, "queue", nameof(queue));
        if (limit is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(limit));
        }

        ct.ThrowIfCancellationRequested();
        return await SetControlAsync(ControlFields.Limit(queue), limit is { } set ? RedisText.Integer(set) : "", "limit", ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await SetControlAsync(ControlFields.Maintenance, maintenanceOn ? "1" : "", "pause", ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var settings = QueueSettingsOf(await database.HashGetAllAsync(_keys.Processing).ConfigureAwait(false), out var maintenance);
        return new ProcessingControls
        {
            MaintenanceOn = maintenance,
            Queues = [.. settings.Values.OrderBy(queue => queue.Name, StringComparer.Ordinal)],
        };
    }

    /// <summary>The queues the processing controls hash pauses or limits, by name, and whether the maintenance pause is on.</summary>
    private static Dictionary<string, QueueSettings> QueueSettingsOf(HashEntry[] fields, out bool maintenance)
    {
        var paused = new HashSet<string>(StringComparer.Ordinal);
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        maintenance = false;
        foreach (var entry in fields)
        {
            var field = (string)entry.Name!;
            if (field == ControlFields.Maintenance)
            {
                maintenance = entry.Value == "1";
            }
            else if (field.StartsWith(ControlFields.Paused(""), StringComparison.Ordinal))
            {
                paused.Add(field[ControlFields.Paused("").Length..]);
            }
            else if (field.StartsWith(ControlFields.Limit(""), StringComparison.Ordinal))
            {
                limits[field[ControlFields.Limit("").Length..]] = (int)RedisText.ParseInteger((string)entry.Value!);
            }
        }

        return paused.Union(limits.Keys).ToDictionary(
            queue => queue,
            queue => new QueueSettings
            {
                Name = queue,
                IsPaused = paused.Contains(queue),
                ConcurrencyLimit = limits.TryGetValue(queue, out var limit) ? limit : null,
            },
            StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct)
    {
        RequireIdentifier(key, NewJob.MaxThrottleKeyLength, "key", nameof(key));
        if (max is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(max));
        }

        ct.ThrowIfCancellationRequested();
        return await SetThrottleAsync(key, "max", ControlFields.Max(key), max is { } set ? RedisText.Integer(set) : "", ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct)
    {
        RequireIdentifier(key, NewJob.MaxThrottleKeyLength, "key", nameof(key));
        ct.ThrowIfCancellationRequested();
        var value = limit is null
            ? ""
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{limit.Limit}:{RedisText.Microseconds(limit.Window)}:{(limit.Kind == RateLimitWindow.Sliding ? "sliding" : "fixed")}");
        return await SetThrottleAsync(key, "rate", ControlFields.Rate(key), value, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var fields = await database.HashGetAllAsync(_keys.Throttles).ConfigureAwait(false);
        var maxes = new Dictionary<string, int>(StringComparer.Ordinal);
        var rates = new Dictionary<string, RateLimit>(StringComparer.Ordinal);
        foreach (var entry in fields)
        {
            var field = (string)entry.Name!;
            var value = (string)entry.Value!;
            if (field.StartsWith(ControlFields.Max(""), StringComparison.Ordinal))
            {
                maxes[field[ControlFields.Max("").Length..]] = (int)RedisText.ParseInteger(value);
            }
            else if (field.StartsWith(ControlFields.Rate(""), StringComparison.Ordinal))
            {
                var parts = value.Split(':');
                rates[field[ControlFields.Rate("").Length..]] = new RateLimit(
                    (int)RedisText.ParseInteger(parts[0]),
                    TimeSpan.FromTicks(RedisText.ParseInteger(parts[1]) * TimeSpan.TicksPerMicrosecond),
                    parts[2] == "sliding" ? RateLimitWindow.Sliding : RateLimitWindow.Fixed);
            }
        }

        return [.. maxes.Keys.Union(rates.Keys).Order(StringComparer.Ordinal).Select(key => new ThrottleSettings
        {
            Key = key,
            ConcurrencyKeyMax = maxes.TryGetValue(key, out var max) ? max : null,
            RateLimit = rates.GetValueOrDefault(key),
        })];
    }

    private async Task<bool> SetControlAsync(string field, string value, string kind, CancellationToken ct)
    {
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.SetProcessingControl.EvaluateAsync(
            database, [_keys.Processing], now, field, value, kind, _keys.ControlsChannelName).ConfigureAwait(false);
        return (long)reply == 1;
    }

    private async Task<bool> SetThrottleAsync(string key, string kind, string field, string value, CancellationToken ct)
    {
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.SetThrottle.EvaluateAsync(
            database, [_keys.Throttles, _keys.Starts(key)], now, kind, field, value, _keys.ControlsChannelName).ConfigureAwait(false);
        return (long)reply == 1;
    }

    private static void RequireIdentifier(string value, int maxLength, string what, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (NewJob.FindIdentifierProblem(value, maxLength) is { } problem)
        {
            throw new ArgumentException($"The {what} is not valid. {problem}", paramName);
        }
    }
}
