using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The job lists: a page of the jobs that match a query, newest first, and of the dead letters to requeue, oldest first.
internal sealed partial class RedisJobStore
{
    private static readonly ImmutableArray<RedisValue> _deadLetterFields = [RedisJobFields.State, RedisJobFields.Name, RedisJobFields.Queue, RedisJobFields.ChangedAt];

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The page is read from one index set, scored by sequence number, in bounded <c>ZRANGE ... BYSCORE REV LIMIT</c>
    /// reads of at most a page, and from the hashes of the jobs those reads name: never a whole index, and never KEYS or
    /// SCAN. The set is the one of the query's index criteria (state, names, queue, tag, correlation id, parent) with the
    /// fewest entries, counted with ZCARD, or the index of every job when the query has none; the names read as one set,
    /// the union of their indexes, and the parent as the set of its children. Every other criterion is checked on each
    /// job: the state, names, queue, parent and creation time on its hash, the tag and correlation id by its score in
    /// their sets. Reads go on, a page of entries at a time, until the page is full or the set ends, so a query whose
    /// criteria few of the set's jobs meet reads more of it.
    /// </para>
    /// <para>
    /// The set's reads and the jobs' hashes are separate reads, each as the server held it then; a job that changes
    /// between them is read as it was when its hash was read.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        // Ids before the cursor in ordinal order are those of lower sequence numbers.
        var bound = page.After is { } after ? _ids.FirstAtOrAfter(after.Value) : RedisJobIds.MaxSequence + 1;
        if (bound <= 1)
        {
            return [];
        }

        var tag = query.Tag is { } tagValue ? _keys.Index(IJobIndex.TagIndex, tagValue) : (RedisKey?)null;
        var correlation = query.CorrelationId is { } correlationId ? _keys.Index(IJobIndex.CorrelationIdIndex, correlationId) : (RedisKey?)null;
        var sources = new List<RedisKey[]>();
        if (query.State is { } state)
        {
            sources.Add([_keys.State(state)]);
        }

        if (query.Names is { } names)
        {
            sources.Add([.. names.Distinct(StringComparer.Ordinal).Select(n => _keys.Namespace(RedisKeys.NameJobsEntry(n)))]);
        }

        if (query.Queue is { } queue)
        {
            sources.Add([_keys.Namespace(RedisKeys.QueueJobsEntry(queue))]);
        }

        if (tag is { } tagKey)
        {
            sources.Add([tagKey]);
        }

        if (correlation is { } correlationKey)
        {
            sources.Add([correlationKey]);
        }

        if (query.ParentId is { } parentId)
        {
            sources.Add([_keys.Children(parentId.Value)]);
        }

        if (sources.Count == 0)
        {
            sources.Add([_keys.AllJobs]);
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        if (await DriverAsync(database, sources).ConfigureAwait(false) is not { } driver)
        {
            return [];
        }

        RedisKey[] memberships = [.. new[] { tag, correlation }.OfType<RedisKey>().Where(k => !driver.Contains(k))];
        return await PageAsync(database, driver, descending: true, bound, page.Size, async ids =>
        {
            var hashes = ids.Select(id => database.HashGetAsync(_keys.Job(id), [.. RedisJobRecord.SummaryFields])).ToList();
            var filed = ids.Select(id => memberships.Select(k => database.SortedSetScoreAsync(k, id)).ToList()).ToList();
            var summaries = new JobSummary?[ids.Count];
            for (var i = 0; i < ids.Count; i++)
            {
                var job = RedisJobRecord.From(ids[i], RedisJobRecord.SummaryFields, await hashes[i].ConfigureAwait(false));
                if (job is null || !Matches(query, job))
                {
                    continue;
                }

                var scores = await Task.WhenAll(filed[i]).ConfigureAwait(false);
                if (scores.All(s => s is not null))
                {
                    summaries[i] = job.ToJobSummary();
                }
            }

            return summaries;
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Read as <see cref="QueryJobsAsync"/> reads, oldest first: from the smallest of the DeadLettered index and the
    /// sets of the query's names, queue and tag, checking every other criterion on each job. A job's time of
    /// dead-lettering is the time of its latest transition, which its hash keeps.
    /// </remarks>
    public async Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        // Ids after the cursor in ordinal order are those of higher sequence numbers.
        long bound = 0;
        if (page.After is { } after)
        {
            var first = _ids.FirstAtOrAfter(after.Value);
            bound = first <= RedisJobIds.MaxSequence && _ids.IdOf(first) == after.Value ? first : first - 1;
        }

        var tag = query.Tag is { } tagValue ? _keys.Index(IJobIndex.TagIndex, tagValue) : (RedisKey?)null;
        var sources = new List<RedisKey[]> { new[] { _keys.State(JobState.DeadLettered) } };
        if (query.Names is { } names)
        {
            sources.Add([.. names.Distinct(StringComparer.Ordinal).Select(n => _keys.Namespace(RedisKeys.NameJobsEntry(n)))]);
        }

        if (query.Queue is { } queue)
        {
            sources.Add([_keys.Namespace(RedisKeys.QueueJobsEntry(queue))]);
        }

        if (tag is { } tagKey)
        {
            sources.Add([tagKey]);
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        if (await DriverAsync(database, sources).ConfigureAwait(false) is not { } driver)
        {
            return [];
        }

        var membership = tag is { } checkedTag && !driver.Contains(checkedTag) ? checkedTag : (RedisKey?)null;
        var deadLettered = ((int)JobState.DeadLettered).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return await PageAsync(database, driver, descending: false, bound, page.Size, async ids =>
        {
            var hashes = ids.Select(id => database.HashGetAsync(_keys.Job(id), RedisJobFields.Read(_deadLetterFields))).ToList();
            var filed = ids.Select(id => membership is { } key ? database.SortedSetScoreAsync(key, id) : Task.FromResult<double?>(0)).ToList();
            var matched = new JobId?[ids.Count];
            for (var i = 0; i < ids.Count; i++)
            {
                var fields = await hashes[i].ConfigureAwait(false);
                var (name, queue, changed) = ((string?)fields[1], (string?)fields[2], (string?)fields[3]);
                if (fields[0] != deadLettered || name is null || queue is null || changed is null
                    || !(query.Names?.Contains(name, StringComparer.Ordinal) ?? true)
                    || (query.Queue is not null && !string.Equals(query.Queue, queue, StringComparison.Ordinal))
                    || !IsWithin(RedisText.Time(RedisText.ParseInteger(changed)), query.DeadLetteredFrom, query.DeadLetteredBefore)
                    || await filed[i].ConfigureAwait(false) is null)
                {
                    continue;
                }

                matched[i] = new JobId(ids[i]);
            }

            return matched;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The set to page through: of the candidate sets, each the union of its index sets, the one with the fewest entries;
    /// null when one of them is empty, so no job can match.
    /// </summary>
    private static async Task<RedisKey[]?> DriverAsync(IDatabase database, List<RedisKey[]> sources)
    {
        if (sources.Count == 1)
        {
            return sources[0];
        }

        var counts = sources.Select(keys => keys.Select(k => database.SortedSetLengthAsync(k)).ToList()).ToList();
        RedisKey[]? smallest = null;
        var fewest = long.MaxValue;
        for (var i = 0; i < sources.Count; i++)
        {
            var count = (await Task.WhenAll(counts[i]).ConfigureAwait(false)).Sum();
            if (count == 0)
            {
                return null;
            }

            if (count < fewest)
            {
                (smallest, fewest) = (sources[i], count);
            }
        }

        return smallest;
    }

    /// <summary>
    /// Pages through the union of <paramref name="driver"/>'s sets from the sequence number <paramref name="bound"/>,
    /// exclusive, down or up, reading at most <paramref name="size"/> entries of each set at a time and keeping the jobs
    /// <paramref name="match"/> keeps, until <paramref name="size"/> are kept or the sets end.
    /// </summary>
    private async Task<List<T>> PageAsync<T>(
        IDatabase database,
        RedisKey[] driver,
        bool descending,
        long bound,
        int size,
        Func<IReadOnlyList<string>, Task<T?[]>> match,
        CancellationToken ct)
        where T : class
    {
        var kept = new List<T>(size);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var reads = await Task.WhenAll(driver.Select(key => RangeBySequenceAsync(database, key, descending, bound, size))).ConfigureAwait(false);
            var read = reads.SelectMany(r => r)
                .Distinct(StringComparer.Ordinal)
                .Select(id => (Id: id, Sequence: _ids.TrySequence(id, out var sequence) ? sequence : 0))
                .Where(c => c.Sequence > 0)
                .ToList();
            var candidates = (descending ? read.OrderByDescending(c => c.Sequence) : read.OrderBy(c => c.Sequence)).Take(size).ToList();
            if (candidates.Count == 0)
            {
                return kept;
            }

            var matched = await match([.. candidates.Select(c => c.Id)]).ConfigureAwait(false);
            foreach (var job in matched)
            {
                if (job is not null)
                {
                    kept.Add(job);
                    if (kept.Count == size)
                    {
                        return kept;
                    }
                }
            }

            // A set read in full, and every entry read taken, ends the union.
            if (reads.All(r => r.Count < size) && read.Count == candidates.Count)
            {
                return kept;
            }

            bound = candidates[^1].Sequence;
        }
    }

    /// <summary>One bounded read of an index set: at most <paramref name="take"/> ids past the sequence number <paramref name="bound"/>.</summary>
    private static async Task<List<string>> RangeBySequenceAsync(IDatabase database, RedisKey key, bool descending, long bound, int take)
    {
        var after = "(" + RedisText.Integer(bound);
        var reply = descending
            ? await database.ExecuteAsync("ZRANGE", key, after, "1", "BYSCORE", "REV", "LIMIT", 0, take).ConfigureAwait(false)
            : await database.ExecuteAsync("ZRANGE", key, after, "+inf", "BYSCORE", "LIMIT", 0, take).ConfigureAwait(false);
        return [.. ((RedisResult[]?)reply ?? []).Select(r => (string)r!)];
    }

    private static bool Matches(JobQuery query, RedisJobRecord job) =>
        (query.State is not { } state || job.State == state)
        && (query.Names?.Contains(job.Name, StringComparer.Ordinal) ?? true)
        && (query.Queue is null || string.Equals(query.Queue, job.Queue, StringComparison.Ordinal))
        && (query.ParentId is null || job[RedisJobFields.ParentId] == query.ParentId.Value)
        && IsWithin(job.TimeOf(RedisJobFields.CreatedAt)!.Value, query.CreatedFrom, query.CreatedBefore);

    private static bool IsWithin(DateTimeOffset time, DateTimeOffset? from, DateTimeOffset? before) =>
        (from is not { } start || time >= start) && (before is not { } end || time < end);
}
