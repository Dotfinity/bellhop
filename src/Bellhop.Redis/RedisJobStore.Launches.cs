using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;
using StackExchange.Redis;

namespace Bellhop.Redis;

// The namespace's dashboard launches: one sorted set of records scored by id, and the counter the ids come from.
internal sealed partial class RedisJobStore
{
    // Kind, launch time, job id, recurring job name, job name and launcher, packed after the id and a colon.
    private const int LaunchRecordParts = 6;

    /// <inheritdoc/>
    /// <remarks>
    /// One script draws the id from the namespace's counter, adds the record and removes the launches past the newest
    /// <paramref name="keep"/>, in one step. The time is the calling node's, kept as whole microseconds.
    /// </remarks>
    public async Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        NewLaunch.Validate(launch, nameof(launch));
        if (launch.JobId is { } jobId && !_ids.TrySequence(jobId.Value, out _))
        {
            throw NewLaunch.ForeignJobId(nameof(launch));
        }

        NewLaunch.RequireKeep(keep, nameof(keep));
        ct.ThrowIfCancellationRequested();

        var record = RedisText.Pack(
            RedisText.Integer((long)launch.Kind),
            RedisText.Integer(RedisText.Microseconds(launch.LaunchedAt)),
            launch.JobId?.Value,
            launch.RecurringJobName,
            launch.JobName,
            launch.LaunchedBy);
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.RecordLaunch.EvaluateAsync(
            database, [_keys.LaunchSequence, _keys.Launches], now, record, RedisText.Integer(keep)).ConfigureAwait(false);
        return RedisText.ParseInteger((string)reply!);
    }

    /// <inheritdoc/>
    /// <remarks>One <c>ZRANGE ... BYSCORE REV LIMIT</c> read of the sorted set, which is one consistent state.</remarks>
    public async Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        // Sent as ZRANGE ... BYSCORE REV: the client sends ZREVRANGEBYSCORE for a descending range, which the store does not use.
        var reply = await database.ExecuteAsync("ZRANGE", _keys.Launches, "+inf", "-inf", "BYSCORE", "REV", "LIMIT", 0, maxCount).ConfigureAwait(false);
        return [.. ((RedisValue[])reply!).Select(m => LaunchOf((string)m!))];
    }

    /// <inheritdoc/>
    public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) =>
        throw new NotSupportedException("The Redis store does not read tag summaries yet.");

    /// <inheritdoc/>
    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) =>
        throw new NotSupportedException("The Redis store does not read throttle keys yet.");

    /// <summary>A launch as the sorted set holds it: its id, a colon and its packed record.</summary>
    /// <exception cref="FormatException">The member is not in the layout's form; the message quotes no part of it.</exception>
    private LaunchInfo LaunchOf(string member)
    {
        var colon = member.IndexOf(':', StringComparison.Ordinal);
        IReadOnlyList<string?> parts;
        try
        {
            parts = colon > 0 ? RedisText.Unpack(member[(colon + 1)..]) : [];
        }
        catch (FormatException)
        {
            parts = [];
        }

        // Any kind is read, one of a newer version too: the stores of a deployment may hold what a newer node recorded.
        if (parts.Count != LaunchRecordParts
            || !int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var kind)
            || parts[1] is null
            || parts[4] is null
            || parts[5] is null)
        {
            throw new FormatException(
                $"A member of the Redis sorted set {_keys.Launches} is not a dashboard launch's record as docs/redis-key-layout.md lays it out.");
        }

        return new LaunchInfo
        {
            Id = RedisText.ParseInteger(member[..colon]),
            Kind = (LaunchKind)kind,
            LaunchedAt = RedisText.Time(RedisText.ParseInteger(parts[1]!)),
            JobId = parts[2] is { } id ? new JobId(id) : null,
            RecurringJobName = parts[3],
            JobName = parts[4]!,
            LaunchedBy = parts[5]!,
        };
    }
}
