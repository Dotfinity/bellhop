using Bellhop.Notifications;
using Bellhop.Redis.Keys;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The conditions alert rules watch, read again at every evaluation from every namespace the register names.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// The most waiting jobs of one key in one namespace, longest waiting first, a throttle-starvation evaluation reads
    /// while a queue is paused: a key whose jobs that waited past the tolerance are all in paused queues, behind that many
    /// of them, is not seen as starved.
    /// </summary>
    private const int _maxStarvedReads = 10_000;

    /// <summary>The subjects the rule's condition holds for now, across every namespace, in ordinal order.</summary>
    private async Task<IReadOnlyList<string>> ConditionSubjectsAsync(IDatabase database, IReadOnlyList<string> namespaces, NotificationRule rule, long now)
    {
        var subjects = new SortedSet<string>(StringComparer.Ordinal);
        switch (rule.Trigger)
        {
            case NotificationTrigger.FailureRate:
                await AddFailingJobNamesAsync(database, subjects, rule, now).ConfigureAwait(false);
                break;
            case NotificationTrigger.QueueDepth:
                var depths = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var name in namespaces)
                {
                    foreach (var (queue, depth) in await QueueDepthsAsync(database, new RedisKeys(_keyPrefix, name)).ConfigureAwait(false))
                    {
                        depths[queue] = depths.GetValueOrDefault(queue) + depth;
                    }
                }

                subjects.UnionWith(depths.Where(d => d.Value > rule.Threshold!.Value).Select(d => d.Key));
                break;
            case NotificationTrigger.ThrottleStarved:
                await AddStarvedKeysAsync(database, namespaces, subjects, rule, now).ConfigureAwait(false);
                break;
            default:
                await AddLateRecurringJobsAsync(database, namespaces, subjects, rule, now).ConfigureAwait(false);
                break;
        }

        return [.. subjects];
    }

    /// <summary>
    /// The job names whose failed attempts are more than the threshold of their ended attempts in the window: the totals
    /// less the counts at the end of the latest minute at or before the window's start.
    /// </summary>
    private async Task AddFailingJobNamesAsync(IDatabase database, SortedSet<string> subjects, NotificationRule rule, long now)
    {
        var start = now - RedisText.Microseconds(rule.Window!.Value);
        var totals = await database.HashGetAllAsync(_keys.RateTotals).ConfigureAwait(false);
        var reads = totals
            .Select(t => (Name: (string)t.Name!, Total: (string)t.Value!, Before: database.ExecuteAsync("ZRANGE", _keys.Rate((string)t.Name!), start, "-inf", "BYSCORE", "REV", "LIMIT", 0, 1)))
            .ToList();
        foreach (var (name, total, before) in reads)
        {
            var (attempts, failures) = Counts(total.Split(':'), 0);
            var earlier = (RedisValue[])(await before.ConfigureAwait(false))!;
            var (attemptsBefore, failuresBefore) = earlier.Length == 0 ? (0L, 0L) : Counts(((string)earlier[0]!).Split(':'), 1);
            if (attempts > attemptsBefore && (double)(failures - failuresBefore) / (attempts - attemptsBefore) > rule.Threshold!.Value)
            {
                subjects.Add(name);
            }
        }

        static (long Attempts, long Failures) Counts(string[] parts, int first) =>
            (RedisText.ParseInteger(parts[first]), RedisText.ParseInteger(parts[first + 1]));
    }

    /// <summary>
    /// The throttle keys at their limit now that hold back a job, in a queue that is not paused, Enqueued for longer than
    /// the tolerance; none while the maintenance pause is on. A key without a Max admits one job at a time, as a claim
    /// judges it.
    /// </summary>
    /// <remarks>
    /// The keys judged are the concurrency keys held, at their Max, and the rate-limit keys with a rate limit whose window
    /// holds as many starts as the limit: the settings and the keys held bound them, not the jobs. Each is judged from
    /// each namespace's set of the key's waiting jobs, oldest first: with no queue paused, one ZRANGEBYSCORE ... LIMIT of
    /// a single entry decides; with a queue paused, the jobs' queues are read too, in steps of
    /// <see cref="_alertPageSize"/>, up to <see cref="_maxStarvedReads"/> jobs of the key in each namespace.
    /// </remarks>
    private async Task AddStarvedKeysAsync(IDatabase database, IReadOnlyList<string> namespaces, SortedSet<string> subjects, NotificationRule rule, long now)
    {
        var controls = (await database.HashGetAllAsync(_keys.Processing).ConfigureAwait(false))
            .ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);
        if (controls.GetValueOrDefault(ControlFields.Maintenance) == "1")
        {
            return;
        }

        var pausedPrefix = ControlFields.Paused("");
        var paused = controls.Keys
            .Where(field => field.StartsWith(pausedPrefix, StringComparison.Ordinal))
            .Select(field => field[pausedPrefix.Length..])
            .ToHashSet(StringComparer.Ordinal);
        var throttles = (await database.HashGetAllAsync(_keys.Throttles).ConfigureAwait(false))
            .ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);
        var held = (await database.SetMembersAsync(_keys.HeldConcurrencyKeys).ConfigureAwait(false)).Select(k => (string)k!).ToList();
        var running = held.Select(key => database.StringGetAsync(_keys.Concurrency(key))).ToList();

        var limited = new List<(string Key, Func<RedisKeys, RedisKey> Waiting)>();
        for (var i = 0; i < held.Count; i++)
        {
            var key = held[i];
            var count = await running[i].ConfigureAwait(false);
            var max = throttles.TryGetValue(ControlFields.Max(key), out var setting) ? RedisText.ParseInteger(setting) : 1;
            if ((count.IsNull ? 0 : RedisText.ParseInteger((string)count!)) >= max)
            {
                limited.Add((key, keys => keys.ConcurrencyWaiting(key)));
            }
        }

        var ratePrefix = ControlFields.Rate("");
        foreach (var (field, setting) in throttles.Where(t => t.Key.StartsWith(ratePrefix, StringComparison.Ordinal)))
        {
            var key = field[ratePrefix.Length..];
            var parts = setting.Split(':');
            var (limit, window) = (RedisText.ParseInteger(parts[0]), RedisText.ParseInteger(parts[1]));
            var from = parts[2] == "sliding" ? now - window : now - (now % window);
            var exclude = parts[2] == "sliding" ? Exclude.Start : Exclude.None;
            var used = await database.SortedSetRangeByScoreAsync(_keys.Starts(key), from, double.PositiveInfinity, exclude, skip: limit - 1, take: 1).ConfigureAwait(false);
            if (used.Length > 0)
            {
                limited.Add((key, keys => keys.RateWaiting(key)));
            }
        }

        var waitedSince = now - RedisText.Microseconds(rule.Tolerance!.Value);
        foreach (var (key, waiting) in limited)
        {
            foreach (var name in namespaces)
            {
                var keys = new RedisKeys(_keyPrefix, name);
                if (await WaitsInAQueueNotPausedAsync(database, keys, waiting(keys), waitedSince, paused).ConfigureAwait(false))
                {
                    subjects.Add(key);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Whether a job of a set of one key's waiting jobs, scored by when each last entered Enqueued, has waited since
    /// before <paramref name="waitedSince"/> in a queue that is not paused. Each step starts at the last score the step
    /// before read, passing over the entries of that score read already, as the tag counts do.
    /// </summary>
    private static async Task<bool> WaitsInAQueueNotPausedAsync(IDatabase database, RedisKeys keys, RedisKey waiting, long waitedSince, HashSet<string> paused)
    {
        var take = paused.Count == 0 ? 1 : _alertPageSize;
        double min = double.NegativeInfinity;
        var skip = 0;
        for (var read = 0; read < _maxStarvedReads;)
        {
            var entries = await database.SortedSetRangeByScoreWithScoresAsync(waiting, min, waitedSince, Exclude.Stop, skip: skip, take: take).ConfigureAwait(false);
            if (entries.Length == 0)
            {
                return false;
            }

            if (paused.Count == 0)
            {
                return true;
            }

            var queues = await Task.WhenAll(entries.Select(e => database.HashGetAsync(keys.Job((string)e.Element!), RedisJobFields.Queue))).ConfigureAwait(false);
            if (queues.Any(queue => !queue.IsNull && !paused.Contains((string)queue!)))
            {
                return true;
            }

            read += entries.Length;
            if (entries.Length < take)
            {
                return false;
            }

            var last = entries[^1].Score;
            var tied = entries.Count(e => e.Score == last);
            skip = last == min ? skip + tied : tied;
            min = last;
        }

        return false;
    }

    /// <summary>
    /// The recurring jobs, in every namespace, that are active and whose next run is due more than the tolerance before
    /// now, and the ones with a waiting occurrence due that long before now.
    /// </summary>
    private async Task AddLateRecurringJobsAsync(IDatabase database, IReadOnlyList<string> namespaces, SortedSet<string> subjects, NotificationRule rule, long now)
    {
        var dueBefore = now - RedisText.Microseconds(rule.Tolerance!.Value);
        foreach (var name in namespaces)
        {
            var keys = new RedisKeys(_keyPrefix, name);
            var overdue = database.SortedSetRangeByScoreAsync(keys.RecurringDue, double.NegativeInfinity, dueBefore, Exclude.Stop);
            var waitingNames = await database.SetMembersAsync(keys.RecurringWaiting).ConfigureAwait(false);
            subjects.UnionWith((await overdue.ConfigureAwait(false)).Select(n => (string)n!));
            foreach (var recurring in waitingNames.Select(n => (string)n!))
            {
                var ids = await database.SortedSetRangeByRankAsync(keys.WaitingOccurrences(recurring)).ConfigureAwait(false);
                if (ids.Length == 0)
                {
                    continue;
                }

                var records = await database.HashGetAsync(keys.Occurrences(recurring), ids).ConfigureAwait(false);
                for (var i = 0; i < ids.Length; i++)
                {
                    if (!records[i].IsNull
                        && RedisText.Microseconds(RedisOccurrences.Occurrence(recurring, (string)ids[i]!, (string)records[i]!).ScheduledFor) < dueBefore)
                    {
                        subjects.Add(recurring);
                        break;
                    }
                }
            }
        }
    }
}
