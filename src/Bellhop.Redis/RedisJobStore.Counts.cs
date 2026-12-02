using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// What the dashboard and the metrics read of the jobs as a whole: counts by state and of recent outcomes, queue depths,
// and how long the longest-waiting job has waited.
internal sealed partial class RedisJobStore
{
    /// <summary>How many enqueued jobs one read of the enqueued set takes while it looks for one of a queue not paused.</summary>
    private const int LagCandidates = 100;

    /// <inheritdoc/>
    /// <remarks>
    /// One script reads the nine state indexes with ZCARD and, in the sets of succeeded runs and failed attempts scored
    /// by time, the window's entries as the difference of the ZRANKs of its first and last, so the counts are one
    /// snapshot whatever the number of jobs. A run's outcome goes with its job, when it is deleted or removed by
    /// retention.
    /// </remarks>
    public async Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var states = Enum.GetValues<JobState>();
        var span = RedisText.Microseconds(window);

        // A window reaching before the earliest time a score holds counts the whole history.
        var start = span < now - RedisText.Microseconds(DateTimeOffset.MinValue) ? "(" + RedisText.Integer(now - span) : "-inf";
        var reply = (RedisResult[])(await RedisScripts.CountJobs.EvaluateAsync(
            database, [.. states.Select(_keys.State), _keys.SucceededRuns, _keys.FailedAttempts], now, start).ConfigureAwait(false))!;
        var byState = new Dictionary<JobState, long>(states.Length);
        for (var i = 0; i < states.Length; i++)
        {
            byState[states[i]] = (long)reply[i];
        }

        return new JobCounts(RedisText.Time(now), window, byState, (long)reply[states.Length], (long)reply[states.Length + 1]);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Three round trips: the namespace's queues, each queue's priorities, and the length of each of their ready lists,
    /// whose sum is the queue's depth. The reads take no job's hash, so their cost follows the number of queues and
    /// priorities, not of jobs.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        return await QueueDepthsAsync(database, _keys).ConfigureAwait(false);
    }

    /// <summary>The Enqueued jobs of each of a namespace's queues that has any, from the lengths of its ready lists.</summary>
    private static async Task<Dictionary<string, long>> QueueDepthsAsync(IDatabaseAsync database, RedisKeys keys)
    {
        var queues = (await database.SetMembersAsync(keys.Queues).ConfigureAwait(false)).Select(q => (string)q!).ToList();
        var priorities = queues.Select(q => database.SortedSetRangeByRankAsync(keys.Priorities(q))).ToList();
        var lengths = new List<(string Queue, Task<long> Length)>();
        for (var i = 0; i < queues.Count; i++)
        {
            foreach (var priority in await priorities[i].ConfigureAwait(false))
            {
                lengths.Add((queues[i], database.ListLengthAsync(keys.Ready(queues[i], (int)RedisText.ParseInteger((string)priority!)))));
            }
        }

        var depths = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (queue, length) in lengths)
        {
            var count = await length.ConfigureAwait(false);
            if (count > 0)
            {
                depths[queue] = depths.GetValueOrDefault(queue) + count;
            }
        }

        return depths;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The enqueued set is scored by the time a job last entered Enqueued, so its first entry of a queue that is not
    /// paused is the longest wait. The store reads the processing controls and the set's first entries in one round trip,
    /// and, while a queue is paused, the queues of those entries, going on 100 entries at a time past the paused queues'.
    /// </remarks>
    public async Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var controls = database.HashGetAllAsync(_keys.Processing);
        var first = database.SortedSetRangeByRankWithScoresAsync(_keys.Enqueued, 0, LagCandidates - 1);
        var fields = await controls.ConfigureAwait(false);
        var waiting = await first.ConfigureAwait(false);
        if (fields.Any(f => f.Name == ControlFields.Maintenance && f.Value == "1"))
        {
            return TimeSpan.Zero;
        }

        var pausedPrefix = ControlFields.Paused("");
        var paused = fields
            .Where(f => ((string)f.Name!).StartsWith(pausedPrefix, StringComparison.Ordinal) && f.Value == "1")
            .Select(f => ((string)f.Name!)[pausedPrefix.Length..])
            .ToHashSet(StringComparer.Ordinal);
        for (var skip = 0; waiting.Length > 0;)
        {
            if (paused.Count == 0)
            {
                return Lag(now, waiting[0].Score);
            }

            var queues = waiting.Select(w => database.HashGetAsync(_keys.Job((string)w.Element!), RedisJobFields.Queue)).ToList();
            for (var i = 0; i < waiting.Length; i++)
            {
                var queue = (string?)await queues[i].ConfigureAwait(false);
                if (queue is not null && !paused.Contains(queue))
                {
                    return Lag(now, waiting[i].Score);
                }
            }

            if (waiting.Length < LagCandidates)
            {
                break;
            }

            skip += waiting.Length;
            waiting = await database.SortedSetRangeByRankWithScoresAsync(_keys.Enqueued, skip, skip + LagCandidates - 1).ConfigureAwait(false);
        }

        return TimeSpan.Zero;
    }

    private static TimeSpan Lag(long now, double enqueuedAt) =>
        TimeSpan.FromTicks(Math.Max(0, now - (long)enqueuedAt) * TimeSpan.TicksPerMicrosecond);
}
