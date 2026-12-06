using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// What the tags and throttles pages read: the namespace's tags in use with their counts, and the throttle keys with their
// settings, holders and waiting jobs.
internal sealed partial class RedisJobStore
{
    // How many entries of a tag's set one step reads, each with its job's state.
    private const int _tagCountStep = 100;

    private static readonly RedisValue _succeededState = RedisText.Integer((int)JobState.Succeeded);

    private static readonly RedisValue _deadLetteredState = RedisText.Integer((int)JobState.DeadLettered);

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Tags are in the order they came into use in the namespace: the namespace's tags are a sorted set scored by a
    /// counter the scripts that file a job under a new tag draw from, and a tag keeps its score while it is in use. A page
    /// is read with ZRANGEBYSCORE ... LIMIT after the cursor, which is the score of the page's last tag as a decimal
    /// number. A tag whose set is empty, which the scripts never leave in the sorted set, is passed over.
    /// </para>
    /// <para>
    /// A tag's <see cref="TagSummary.Jobs"/> is one ZCARD of its set. The succeeded and dead-lettered jobs are counted by
    /// reading the set in ZRANGEBYSCORE ... LIMIT steps of 100 entries and each entry's job state, so a tag's counts are
    /// not read from one consistent state, as the jobs list's pages are not: a job that changes state, or comes or goes,
    /// while its tag is counted may be counted in its old state, its new one, or neither. A job whose hash has expired
    /// before retention removed it counts in <see cref="TagSummary.Jobs"/> only. The read costs a round trip for every 100
    /// jobs of a tag; the tags of a page are counted side by side.
    /// </para>
    /// </remarks>
    public async Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        long? after = null;
        if (page.After is not null)
        {
            after = long.TryParse(page.After, NumberStyles.None, CultureInfo.InvariantCulture, out var score)
                ? score
                : throw new ArgumentException("The cursor is not one the Redis store gives: it gives the decimal score of a page's last tag.", nameof(page));
        }

        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);

        // One tag more than the page holds, to tell whether another page follows.
        var listed = new List<(string Tag, long Score, long Jobs)>(page.Size + 1);
        while (listed.Count <= page.Size)
        {
            var wanted = page.Size + 1 - listed.Count;
            var read = await database.SortedSetRangeByScoreWithScoresAsync(
                _keys.Tags, after ?? double.NegativeInfinity, double.PositiveInfinity, after is null ? Exclude.None : Exclude.Start, skip: 0, take: wanted)
                .ConfigureAwait(false);
            var sizes = read.Select(entry => database.SortedSetLengthAsync(_keys.Index(IJobIndex.TagIndex, (string)entry.Element!))).ToList();
            for (var i = 0; i < read.Length; i++)
            {
                var jobs = await sizes[i].ConfigureAwait(false);
                if (jobs > 0)
                {
                    listed.Add(((string)read[i].Element!, (long)read[i].Score, jobs));
                }
            }

            if (read.Length < wanted)
            {
                break;
            }

            after = (long)read[^1].Score;
        }

        var tags = listed.Take(page.Size).ToList();
        var outcomes = await Task.WhenAll(tags.Select(t => CountOutcomesAsync(database, _keys.Index(IJobIndex.TagIndex, t.Tag), ct))).ConfigureAwait(false);
        return new TagSummaryList
        {
            Tags = [.. tags.Select((t, i) => new TagSummary { Tag = t.Tag, Jobs = t.Jobs, Succeeded = outcomes[i].Succeeded, DeadLettered = outcomes[i].DeadLettered })],
            Next = listed.Count > page.Size ? RedisText.Integer(tags[^1].Score) : null,
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The keys are those of the store-wide throttles hash, as <see cref="GetThrottlesAsync"/> reads it, and the
    /// store-wide set of the concurrency keys a running job holds, read whole: the operators' settings and the keys held
    /// right now bound both, as at most one key is held per Processing job. Only the keys of the page are read further,
    /// side by side: <see cref="ThrottleKeyState.Running"/> is the key's store-wide counter, which a claim judges the Max
    /// against; the holders are the first of the namespace's set of the key's holders, by rank; and
    /// <see cref="ThrottleKeyState.Waiting"/> and <see cref="ThrottleKeyState.WaitingSince"/> are the size and the lowest
    /// score of the namespace's set of the enqueued jobs of the key, which is scored by when each last entered Enqueued.
    /// The scripts that move a job into or out of Enqueued or Processing keep those sets in the same step, so the read
    /// never reads a job.
    /// </para>
    /// <para>
    /// The keys are read side by side, so they are not read from one consistent state: a job that starts, ends or is
    /// enqueued meanwhile may be counted before or after its change.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        ThrottleKeyState.ValidateRead(after, maxCount);
        ct.ThrowIfCancellationRequested();

        var settings = (await GetThrottlesAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Key, StringComparer.Ordinal);
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var held = (await database.SetMembersAsync(_keys.HeldConcurrencyKeys).ConfigureAwait(false)).Select(k => (string)k!);
        var keys = settings.Keys
            .Union(held, StringComparer.Ordinal)
            .Where(key => after is null || string.CompareOrdinal(key, after) > 0)
            .Order(StringComparer.Ordinal)
            .Take(maxCount)
            .ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        var reads = keys.Select(key => (
            Running: database.StringGetAsync(_keys.Concurrency(key)),
            Holders: database.SortedSetRangeByRankAsync(_keys.ConcurrencyHolders(key), 0, ThrottleKeyState.MaxListedHolders - 1),
            Waiting: database.SortedSetLengthAsync(_keys.ConcurrencyWaiting(key)),
            Longest: database.SortedSetRangeByRankWithScoresAsync(_keys.ConcurrencyWaiting(key), 0, 0))).ToList();
        var states = new ThrottleKeyState[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var count = await reads[i].Running.ConfigureAwait(false);
            var holders = await reads[i].Holders.ConfigureAwait(false);
            var waiting = await reads[i].Waiting.ConfigureAwait(false);
            var longest = await reads[i].Longest.ConfigureAwait(false);
            var setting = settings.GetValueOrDefault(key);
            states[i] = new ThrottleKeyState
            {
                Key = key,
                ConcurrencyKeyMax = setting?.ConcurrencyKeyMax,
                RateLimit = setting?.RateLimit,
                Running = count.IsNull ? 0 : RedisText.ParseInteger((string)count!),
                Holders = [.. holders.Select(id => new JobId((string)id!))],
                Waiting = waiting,
                WaitingSince = longest.Length == 0 ? null : RedisText.Time((long)longest[0].Score),
            };
        }

        return states;
    }

    /// <summary>
    /// How many of the jobs a tag's set lists are Succeeded and how many DeadLettered, read in steps of
    /// <see cref="_tagCountStep"/> entries from the lowest score up. Entries that share a score, which only ids the store
    /// never gave can, are passed over by their number within the score, so each entry is read once while the set holds
    /// still.
    /// </summary>
    private async Task<(long Succeeded, long DeadLettered)> CountOutcomesAsync(IDatabase database, RedisKey set, CancellationToken ct)
    {
        long succeeded = 0;
        long deadLettered = 0;
        var min = "-inf";
        long? minScore = null;
        var skip = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var entries = await RangeByScoreAsync(database, set, min, skip, _tagCountStep).ConfigureAwait(false);
            var states = entries.Select(e => database.HashGetAsync(_keys.Job(e.Member), RedisJobFields.State)).ToList();
            foreach (var state in states)
            {
                var value = await state.ConfigureAwait(false);
                succeeded += value == _succeededState ? 1 : 0;
                deadLettered += value == _deadLetteredState ? 1 : 0;
            }

            if (entries.Count < _tagCountStep)
            {
                return (succeeded, deadLettered);
            }

            var last = entries[^1].Score;
            var tied = entries.Count(e => e.Score == last);
            if (minScore == last)
            {
                skip += tied;
            }
            else
            {
                minScore = last;
                min = RedisText.Integer(last);
                skip = tied;
            }
        }
    }
}
