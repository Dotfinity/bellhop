using Bellhop.Notifications;
using StackExchange.Redis;

namespace Bellhop.Redis;

// The conditions alert rules watch, read again at every evaluation from every namespace the register names.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// The most enqueued jobs of one namespace, longest waiting first, a throttle-starvation evaluation reads: a starved
    /// key whose jobs all wait behind that many older ones of other keys is not seen until those are claimed.
    /// </summary>
    private const int MaxStarvedReads = 10_000;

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
    private async Task AddStarvedKeysAsync(IDatabase database, IReadOnlyList<string> namespaces, SortedSet<string> subjects, NotificationRule rule, long now)
    {
        var controls = (await database.HashGetAllAsync(_keys.Processing).ConfigureAwait(false))
            .ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);
        if (controls.GetValueOrDefault(ControlFields.Maintenance) == "1")
        {
            return;
        }

        var concurrencyKeys = new HashSet<string>(StringComparer.Ordinal);
        var rateKeys = new HashSet<string>(StringComparer.Ordinal);
        var waitedSince = now - RedisText.Microseconds(rule.Tolerance!.Value);
        foreach (var name in namespaces)
        {
            var keys = new RedisKeys(_keyPrefix, name);
            for (var skip = 0; skip < MaxStarvedReads; skip += AlertPageSize)
            {
                var waiting = await database.SortedSetRangeByScoreAsync(keys.Enqueued, double.NegativeInfinity, waitedSince, Exclude.Stop, skip: skip, take: AlertPageSize)
                    .ConfigureAwait(false);
                var reads = waiting
                    .Select(id => database.HashGetAsync(keys.Job((string)id!), [RedisJobFields.Queue, RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey]))
                    .ToList();
                foreach (var read in reads)
                {
                    var fields = await read.ConfigureAwait(false);
                    if (fields[0].IsNull || controls.ContainsKey(ControlFields.Paused((string)fields[0]!)))
                    {
                        continue;
                    }

                    if (!fields[1].IsNull)
                    {
                        concurrencyKeys.Add((string)fields[1]!);
                    }

                    if (!fields[2].IsNull)
                    {
                        rateKeys.Add((string)fields[2]!);
                    }
                }

                if (waiting.Length < AlertPageSize)
                {
                    break;
                }
            }
        }

        var full = concurrencyKeys
            .Select(key => (Key: key, Running: database.StringGetAsync(_keys.Concurrency(key)), Max: database.HashGetAsync(_keys.Throttles, ControlFields.Max(key))))
            .ToList();
        var limited = rateKeys.Select(key => (Key: key, Rate: database.HashGetAsync(_keys.Throttles, ControlFields.Rate(key)))).ToList();
        foreach (var (key, running, max) in full)
        {
            var count = await running.ConfigureAwait(false);
            var limit = await max.ConfigureAwait(false);
            if ((count.IsNull ? 0 : RedisText.ParseInteger((string)count!)) >= (limit.IsNull ? 1 : RedisText.ParseInteger((string)limit!)))
            {
                subjects.Add(key);
            }
        }

        foreach (var (key, rate) in limited)
        {
            if ((string?)await rate.ConfigureAwait(false) is not { } setting)
            {
                continue;
            }

            var parts = setting.Split(':');
            var (limit, window) = (RedisText.ParseInteger(parts[0]), RedisText.ParseInteger(parts[1]));
            var from = parts[2] == "sliding" ? now - window : now - (now % window);
            var exclude = parts[2] == "sliding" ? Exclude.Start : Exclude.None;
            var used = await database.SortedSetRangeByScoreAsync(_keys.Starts(key), from, double.PositiveInfinity, exclude, skip: limit - 1, take: 1).ConfigureAwait(false);
            if (used.Length > 0)
            {
                subjects.Add(key);
            }
        }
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
