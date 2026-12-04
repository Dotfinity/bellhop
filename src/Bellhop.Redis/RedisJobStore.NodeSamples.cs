using Bellhop.Nodes;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// The namespace's node samples: one hash of records by time and node, and the same names scored by time.
internal sealed partial class RedisJobStore
{
    // Processor share, working set, GC heap, thread-pool queue, in flight, concurrency and utilisation; the two worker
    // figures empty for a node without the worker.
    private const int NodeSampleRecordParts = 7;

    // The most samples one removal script removes, the bound on every script's loop; a larger count takes several calls.
    private const int NodeSampleRemovalStep = 500;

    // The most samples one step of a read names.
    private const int NodeSamplePage = 500;

    /// <inheritdoc/>
    /// <remarks>
    /// One script checks the records hash for the sample's name, its time and node, and writes the record, its place by
    /// time, and its node's latest time when it is later, in one step. The time is the node's, kept as whole microseconds; the shares are kept as the bits of their
    /// doubles, so they read back exactly.
    /// </remarks>
    public async Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        NodeSample.Validate(sample, nameof(sample));
        ct.ThrowIfCancellationRequested();

        var takenAt = RedisText.Microseconds(sample.TakenAt);
        var record = string.Join(
            ':',
            Bits(sample.Cpu),
            RedisText.Integer(sample.WorkingSet),
            RedisText.Integer(sample.GcHeap),
            RedisText.Integer(sample.ThreadPoolQueue),
            RedisText.Integer(sample.InFlight),
            sample.Concurrency is { } concurrency ? RedisText.Integer(concurrency) : "",
            sample.WorkerUtilisation is { } utilisation ? Bits(utilisation) : "");
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        await RedisScripts.WriteNodeSample.EvaluateAsync(
            database,
            [_keys.NodeSamples, _keys.NodeSampleTimes, _keys.NodeSampleNodes],
            now,
            SampleName(takenAt, sample.Node),
            RedisText.Integer(takenAt),
            record,
            sample.Node).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The samples by time are read from <paramref name="since"/>, kept as whole microseconds, in bounded steps, each
    /// followed by one HMGET of their records; a sample a removal took between the two is left out. The samples are
    /// ordered here.
    /// </remarks>
    public async Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadNodeSamplesAsync(since, null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Samples are kept by time only, so the read is <see cref="GetNodeSamplesAsync(DateTimeOffset, CancellationToken)"/>'s,
    /// of every node's samples since <paramref name="since"/>, but for the records: a step's HMGET reads only the named
    /// nodes' records.
    /// </remarks>
    public async Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        var named = StorePages.ValidateNodes(nodes, nameof(nodes));
        ct.ThrowIfCancellationRequested();
        return named.Count == 0 ? [] : await ReadNodeSamplesAsync(since, named.ToHashSet(StringComparer.Ordinal), ct).ConfigureAwait(false);
    }

    /// <summary>The samples taken at or after <paramref name="since"/>, of the nodes named, or of every node for null.</summary>
    private async Task<IReadOnlyList<NodeSample>> ReadNodeSamplesAsync(DateTimeOffset since, HashSet<string>? nodes, CancellationToken ct)
    {
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var samples = new List<NodeSample>();

        // A step starts at the score of the last name read, past the places of that score read already, so samples of
        // one time spanning two steps are each read once; a name a write put among them in between moves the rest one
        // place on, and the names already read are left out when read again.
        double from = RedisText.Microseconds(since);
        var skip = 0;
        var readAtFrom = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await database.SortedSetRangeByScoreWithScoresAsync(
                _keys.NodeSampleTimes, from, double.PositiveInfinity, skip: skip, take: NodeSamplePage).ConfigureAwait(false);
            if (page.Length == 0)
            {
                break;
            }

            var names = page
                .Select(e => (Name: (string)e.Element!, e.Score))
                .Where(e => !(e.Score == from && readAtFrom.Contains(e.Name)) && (nodes is null || nodes.Contains(NodeOfSample(e.Name))))
                .Select(e => e.Name)
                .ToList();
            if (names.Count > 0)
            {
                var records = await database.HashGetAsync(_keys.NodeSamples, [.. names.Select(n => (RedisValue)n)]).ConfigureAwait(false);
                for (var i = 0; i < names.Count; i++)
                {
                    if (!records[i].IsNull)
                    {
                        samples.Add(NodeSampleOf(names[i], (string)records[i]!));
                    }
                }
            }

            if (page.Length < NodeSamplePage)
            {
                break;
            }

            var last = page[^1].Score;
            if (last != from)
            {
                from = last;
                skip = 0;
                readAtFrom.Clear();
            }

            var atFrom = page.Where(e => e.Score == from).Select(e => (string)e.Element!).ToList();
            skip += atFrom.Count;
            readAtFrom.UnionWith(atFrom);
        }

        return [.. samples.OrderBy(s => s.Node, StringComparer.Ordinal).ThenBy(s => s.TakenAt)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Each script removes the oldest samples before <paramref name="before"/>, kept as whole microseconds, at most
    /// <see cref="NodeSampleRemovalStep"/> of them in one step, so of removals at once each removes its own; a larger
    /// <paramref name="maxCount"/> takes further steps while every step finds as many as it may remove.
    /// </remarks>
    public async Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var until = RedisText.Integer(RedisText.Microseconds(before));
        var removed = 0;
        while (removed < maxCount)
        {
            ct.ThrowIfCancellationRequested();
            var step = Math.Min(maxCount - removed, NodeSampleRemovalStep);
            var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
            var reply = await RedisScripts.RemoveNodeSamples.EvaluateAsync(
                database, [_keys.NodeSamples, _keys.NodeSampleTimes, _keys.NodeSampleNodes], now, until, RedisText.Integer(step)).ConfigureAwait(false);
            var count = (int)(long)reply;
            removed += count;
            if (count < step)
            {
                break;
            }
        }

        return removed;
    }

    /// <summary>A sample's name in both keys: its time, then its node, which may hold colons.</summary>
    private static string SampleName(long takenAt, string node) => RedisText.Integer(takenAt) + ":" + node;

    /// <summary>The node of a sample's name: the text after the time's colon.</summary>
    private static string NodeOfSample(string name) => name[(name.IndexOf(':', StringComparison.Ordinal) + 1)..];

    /// <summary>A share as the decimal value of its double's bits, which every Lua reads and writes back unchanged.</summary>
    private static string Bits(double share) => RedisText.Integer(BitConverter.DoubleToInt64Bits(share));

    /// <summary>A sample as the records hash holds it, under its name.</summary>
    /// <exception cref="FormatException">The name or the record is not in the layout's form; the message quotes neither.</exception>
    private NodeSample NodeSampleOf(string name, string record)
    {
        var separator = name.IndexOf(':', StringComparison.Ordinal);
        var parts = record.Split(':');
        if (separator < 1 || separator == name.Length - 1 || parts.Length != NodeSampleRecordParts || (parts[5].Length == 0) != (parts[6].Length == 0))
        {
            throw new FormatException(
                $"A sample in the Redis hash {_keys.NodeSamples} is not a node sample's as docs/redis-key-layout.md lays it out.");
        }

        return new NodeSample
        {
            Node = name[(separator + 1)..],
            TakenAt = RedisText.Time(RedisText.ParseInteger(name[..separator])),
            Cpu = BitConverter.Int64BitsToDouble(RedisText.ParseInteger(parts[0])),
            WorkingSet = RedisText.ParseInteger(parts[1]),
            GcHeap = RedisText.ParseInteger(parts[2]),
            ThreadPoolQueue = RedisText.ParseInteger(parts[3]),
            InFlight = Count(parts[4]),
            Concurrency = parts[5].Length == 0 ? null : Count(parts[5]),
            WorkerUtilisation = parts[6].Length == 0 ? null : BitConverter.Int64BitsToDouble(RedisText.ParseInteger(parts[6])),
        };

        int Count(string part) => RedisText.ParseInteger(part) is var value and >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new FormatException($"A sample in the Redis hash {_keys.NodeSamples} holds a count out of range.");
    }
}
