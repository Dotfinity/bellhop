using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;
using StackExchange.Redis;

namespace Bellhop.Redis;

// What the tags and throttles pages read: the namespace's tags in use with their counts, and the throttle keys with their
// settings, holders and waiting jobs.
internal sealed partial class RedisJobStore
{
    // How many entries of a tag's set one step reads, each with its job's state.
    private const int TagCountStep = 100;

    // How many processing or enqueued jobs one read of the throttles page takes from a set.
    private const int ThrottleReadStep = 1_000;

    private static readonly RedisValue SucceededState = RedisText.Integer((int)JobState.Succeeded);

    private static readonly RedisValue DeadLetteredState = RedisText.Integer((int)JobState.DeadLettered);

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
    /// The settings are the store-wide throttles hash, as <see cref="GetThrottlesAsync"/> reads it, and the keys held are
    /// read from the Processing index of every namespace in the store-wide register of namespaces, and of the store's own,
    /// with each job's concurrency key. <see cref="ThrottleKeyState.Running"/> is the key's store-wide counter, which a
    /// claim judges the Max against.
    /// </para>
    /// <para>
    /// <see cref="ThrottleKeyState.Waiting"/> and <see cref="ThrottleKeyState.WaitingSince"/> are counted among only the
    /// namespace's 10,000 longest-waiting enqueued jobs, read from the enqueued set, which is scored by when each job last
    /// entered Enqueued, as the throttle-starvation alert reads them: a key whose waiting jobs all wait behind 10,000 older
    /// ones is shown with none waiting. The keys are read side by side and in several steps, so they are not read from one
    /// consistent state: a job that starts, ends or is enqueued meanwhile may be counted before or after its change.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        ThrottleKeyState.ValidateRead(after, maxCount);
        ct.ThrowIfCancellationRequested();

        var settings = (await GetThrottlesAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Key, StringComparer.Ordinal);
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var namespaces = (await database.SetMembersAsync(_keys.Namespaces).ConfigureAwait(false))
            .Select(n => (string)n!)
            .Where(StoreNamespace.IsValid)
            .Append(_namespace)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var held = new HashSet<string>(StringComparer.Ordinal);
        var holders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in namespaces)
        {
            var own = string.Equals(name, _namespace, StringComparison.Ordinal);
            await foreach (var (id, key) in ConcurrencyKeysAsync(database, new RedisKeys(_keyPrefix, name), JobState.Processing, int.MaxValue, ct).ConfigureAwait(false))
            {
                held.Add(key);
                if (own)
                {
                    if (!holders.TryGetValue(key, out var ids))
                    {
                        holders.Add(key, ids = []);
                    }

                    ids.Add(id);
                }
            }
        }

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

        var running = keys.Select(key => database.StringGetAsync(_keys.Concurrency(key))).ToList();
        var listed = keys.ToHashSet(StringComparer.Ordinal);
        var waiting = new Dictionary<string, (long Count, long Since)>(StringComparer.Ordinal);
        await foreach (var (since, key) in ConcurrencyKeysAsync(database, _keys, JobState.Enqueued, MaxStarvedReads, ct).ConfigureAwait(false))
        {
            if (listed.Contains(key))
            {
                // The enqueued set is read oldest first, so a key's first job is its longest-waiting.
                waiting[key] = waiting.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.Since) : (1, RedisText.ParseInteger(since));
            }
        }

        var states = new ThrottleKeyState[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var count = await running[i].ConfigureAwait(false);
            var setting = settings.GetValueOrDefault(key);
            var hasWaiting = waiting.TryGetValue(key, out var waits);
            states[i] = new ThrottleKeyState
            {
                Key = key,
                ConcurrencyKeyMax = setting?.ConcurrencyKeyMax,
                RateLimit = setting?.RateLimit,
                Running = count.IsNull ? 0 : RedisText.ParseInteger((string)count!),
                Holders = holders.TryGetValue(key, out var ids)
                    ? [.. ids.Order(StringComparer.Ordinal).Take(ThrottleKeyState.MaxListedHolders).Select(id => new JobId(id))]
                    : [],
                Waiting = hasWaiting ? waits.Count : 0,
                WaitingSince = hasWaiting ? RedisText.Time(waits.Since) : null,
            };
        }

        return states;
    }

    /// <summary>
    /// How many of the jobs a tag's set lists are Succeeded and how many DeadLettered, read in steps of
    /// <see cref="TagCountStep"/> entries from the lowest score up. Entries that share a score, which only ids the store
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
            var entries = await RangeByScoreAsync(database, set, min, skip, TagCountStep).ConfigureAwait(false);
            var states = entries.Select(e => database.HashGetAsync(_keys.Job(e.Member), RedisJobFields.State)).ToList();
            foreach (var state in states)
            {
                var value = await state.ConfigureAwait(false);
                succeeded += value == SucceededState ? 1 : 0;
                deadLettered += value == DeadLetteredState ? 1 : 0;
            }

            if (entries.Count < TagCountStep)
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

    /// <summary>
    /// The jobs of the namespace whose keys <paramref name="keys"/> names that are in <paramref name="state"/> and have a
    /// concurrency key, read from the state's set in steps, with each one's score as a decimal string (Enqueued: from
    /// the enqueued set, by when it entered Enqueued, oldest first) or its id (Processing: from the Processing index),
    /// and its key; at most <paramref name="most"/> jobs are read. A job that left the state since the set was read is
    /// passed over.
    /// </summary>
    /// <remarks>
    /// Each step starts after the score of the step before's last entry, not at an offset, so a job that leaves the set
    /// between steps does not shift the rest past the read. Entries that share the last score, as enqueued jobs of the
    /// same millisecond do, are passed over by their number within the score, as <see cref="CountOutcomesAsync"/> does.
    /// </remarks>
    private static async IAsyncEnumerable<(string Item, string Key)> ConcurrencyKeysAsync(
        IDatabase database, RedisKeys keys, JobState state, int most, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var set = state == JobState.Enqueued ? keys.Enqueued : keys.State(state);
        var wanted = RedisText.Integer((int)state);
        var min = "-inf";
        long? minScore = null;
        var skip = 0;
        for (var read = 0; read < most;)
        {
            ct.ThrowIfCancellationRequested();
            var take = Math.Min(ThrottleReadStep, most - read);
            var entries = await RangeByScoreAsync(database, set, min, skip, take).ConfigureAwait(false);
            read += entries.Count;
            var reads = entries.Select(e => database.HashGetAsync(keys.Job(e.Member), [RedisJobFields.State, RedisJobFields.ConcurrencyKey])).ToList();
            for (var i = 0; i < entries.Count; i++)
            {
                var fields = await reads[i].ConfigureAwait(false);
                if (fields[0] == wanted && !fields[1].IsNull)
                {
                    yield return (state == JobState.Enqueued ? RedisText.Integer(entries[i].Score) : entries[i].Member, (string)fields[1]!);
                }
            }

            if (entries.Count < take)
            {
                yield break;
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
