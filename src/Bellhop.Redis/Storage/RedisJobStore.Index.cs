using System.Collections.Immutable;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The secondary index (IJobIndex), and the tags a running job's handler adds, which it files there.
internal sealed partial class RedisJobStore
{
    private static readonly ImmutableArray<RedisValue> _tagFields = [RedisJobFields.State, RedisJobFields.LeaseToken, RedisJobFields.Tags];

    /// <inheritdoc/>
    /// <remarks>
    /// An entry is a member of the sorted set of the index and value, scored by the job's sequence number; the job's
    /// entries set records the set, so deleting the job removes the entry. An id the store never gave is scored below
    /// every sequence number.
    /// </remarks>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        SetIndexEntryAsync("add", jobId, index, value, ct);

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        SetIndexEntryAsync("remove", jobId, index, value, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// The order is the namespace's jobs by sequence number, which is their ids' ordinal order, after every id the store
    /// never gave, in ordinal order too. A page is one ZRANGEBYSCORE ... LIMIT read of the set, from the score of
    /// <see cref="JobIndexPage.After"/>; only after an id the store never gave does it first pass over the entries that
    /// share that id's score and come before it.
    /// </remarks>
    public async Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
    {
        RequireEntry(index, value);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var key = _keys.Index(index, value);
        if (page.After is not { } after)
        {
            return [.. (await RangeByScoreAsync(database, key, "-inf", 0, page.Size).ConfigureAwait(false)).Select(m => new JobId(m.Member))];
        }

        if (_ids.TrySequence(after.Value, out var sequence))
        {
            return [.. (await RangeByScoreAsync(database, key, "(" + RedisText.Integer(sequence), 0, page.Size).ConfigureAwait(false))
                .Select(m => new JobId(m.Member))];
        }

        // Members of the cursor's own score sort by their bytes; those up to the cursor are passed over.
        var score = RedisJobIds.ForeignScore(after.Value);
        var ids = new List<JobId>(page.Size);
        for (var skip = 0; ;)
        {
            var read = await RangeByScoreAsync(database, key, RedisText.Integer(score), skip, page.Size).ConfigureAwait(false);
            foreach (var (member, memberScore) in read)
            {
                if (memberScore != score || string.CompareOrdinal(member, after.Value) > 0)
                {
                    ids.Add(new JobId(member));
                    if (ids.Count == page.Size)
                    {
                        return ids;
                    }
                }
            }

            if (read.Count < page.Size)
            {
                return ids;
            }

            skip += read.Count;
        }
    }

    /// <inheritdoc/>
    public async Task<long> CountAsync(string index, string value, CancellationToken ct)
    {
        RequireEntry(index, value);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        return await database.SortedSetLengthAsync(_keys.Index(index, value)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The store reads the job's state, lease token and tags; a held job that carries the tag already is left as it is,
    /// and one that carries <see cref="NewJob.MaxTagCount"/> is refused. The script checks the job is still held and
    /// its tags are those read, or answers STALE for another read, and stores the tags and the entry together.
    /// </remarks>
    public async Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentNullException.ThrowIfNull(tag);
        if (JobTags.FindProblem(tag) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid. {problem} {JobTags.Shape}", nameof(tag));
        }

        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var entry = RedisKeys.IndexEntry(IJobIndex.TagIndex, tag);
        RedisKey[] keys = [_keys.Job(jobId), _keys.Namespace(entry), _keys.Entries(jobId.Value), _keys.Tags, _keys.TagSequence];
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var fields = await database.HashGetAsync(_keys.Job(jobId), RedisJobFields.Read(_tagFields)).ConfigureAwait(false);
            if (fields[0] != _processing || fields[1] != leaseToken)
            {
                return false;
            }

            var stored = (string?)fields[2];
            var tags = stored is null ? [] : RedisText.Unpack(stored);
            if (tags.Contains(tag, StringComparer.Ordinal))
            {
                return true;
            }

            if (tags.Count >= NewJob.MaxTagCount)
            {
                throw new ArgumentException(
                    $"Job {jobId} already carries {NewJob.MaxTagCount} tags, the most a job carries, so the tag was not added.", nameof(tag));
            }

            var reply = await RedisScripts.AddJobTag.EvaluateAsync(
                database, keys, now, leaseToken, stored ?? "", RedisText.Pack([.. tags, tag]), jobId.Value, entry, tag).ConfigureAwait(false);
            if (IsStale(reply))
            {
                RequireAnotherRead(read, "add the tag");
                continue;
            }

            return (long)reply == 1;
        }
    }

    private async Task<bool> SetIndexEntryAsync(string change, JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        RequireEntry(index, value);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var entry = RedisKeys.IndexEntry(index, value);
        var isTag = string.Equals(index, IJobIndex.TagIndex, StringComparison.Ordinal);
        RedisKey[] keys = isTag
            ? [_keys.Namespace(entry), _keys.Entries(jobId.Value), _keys.Tags, _keys.TagSequence]
            : [_keys.Namespace(entry), _keys.Entries(jobId.Value)];
        var reply = await RedisScripts.SetIndexEntry.EvaluateAsync(
            database,
            keys,
            now,
            change,
            jobId.Value,
            RedisText.Integer(_ids.IndexScore(jobId.Value)),
            entry,
            isTag ? "1" : "",
            value).ConfigureAwait(false);
        return (long)reply == 1;
    }

    /// <summary>
    /// One ZRANGEBYSCORE ... LIMIT read of a sorted set from <paramref name="min"/> up, with each member's score. Scores
    /// are integers below 2^53, so a double holds them exactly.
    /// </summary>
    private static async Task<List<(string Member, long Score)>> RangeByScoreAsync(IDatabase database, RedisKey key, string min, int skip, int take)
    {
        var reply = await database.ExecuteAsync("ZRANGEBYSCORE", key, min, "+inf", "WITHSCORES", "LIMIT", skip, take).ConfigureAwait(false);
        var parts = (RedisResult[]?)reply ?? [];
        var members = new List<(string, long)>(parts.Length);

        // RESP2 answers member, score, member, score; RESP3 answers a pair per member.
        if (parts.Length > 0 && parts[0].Resp2Type == ResultType.Array)
        {
            foreach (var pair in parts.Select(p => (RedisResult[])p!))
            {
                members.Add(((string)pair[0]!, ScoreOf(pair[1])));
            }

            return members;
        }

        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            members.Add(((string)parts[i]!, ScoreOf(parts[i + 1])));
        }

        return members;

        static long ScoreOf(RedisResult score) => (long)double.Parse((string)score!, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static void RequireEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }
}
