using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// The registry of the namespace's worker nodes.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// How long a node's record and its place among the heartbeats are kept after its last heartbeat: long after the
    /// registry let it go, so the rules that watch lost nodes can still read when it was last seen and whether it stopped
    /// cleanly: the longest NodeLostAfter an evaluation may give, and a day for the evaluation to come.
    /// </summary>
    private static readonly TimeSpan NodeRecordKept = NotificationRule.MaxDuration + TimeSpan.FromDays(1);

    /// <summary>The most nodes one step of the read of the nodes seen since a time reads from a set.</summary>
    private const int SeenNodeStep = 1000;

    /// <summary>The most stale registrations one heartbeat lets go; the next heartbeat lets go of the rest.</summary>
    private const int StaleNodesPerHeartbeat = 500;

    /// <inheritdoc/>
    /// <remarks>
    /// The node's registration is the registry's entry scored by the heartbeat's time, and its entry among the registry's
    /// names in byte order; the heartbeat also removes the registrations older than StaleNodeAge, up to 500 of them, from
    /// both, so any node's heartbeat lets a stopped node go, and a node let go during a long pause registers again with
    /// its next heartbeat. On a worker node the call then runs the duties of the generation
    /// marker, as a claim does, and, while the node remembers a reset it detected, checks the reset record: writes it
    /// again when it is missing or holds an older reset, and forgets the reset once it is acknowledged. A duty that fails
    /// is logged (GenerationDutyFailed) and does not fail the recorded heartbeat, and the next call runs it again.
    /// </remarks>
    public async Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        // A reset may have emptied the register of namespaces, so every heartbeat records it again while reconciling.
        var records = RecordsNamespace || _readiness.State == RedisStoreState.Reconciling;
        RedisKey[] keys = records
            ? [_keys.Nodes, _keys.NodeHeartbeats, _keys.Node(heartbeat.Node), _keys.NodesByName, _keys.Namespaces]
            : [_keys.Nodes, _keys.NodeHeartbeats, _keys.Node(heartbeat.Node), _keys.NodesByName];
        await RedisScripts.RecordHeartbeat.EvaluateAsync(
            database,
            keys,
            now,
            heartbeat.Node,
            RedisText.Pack(heartbeat.Names.Order(StringComparer.Ordinal)),
            RedisText.Pack(heartbeat.RecurringJobs.OrderBy(j => j.Key, StringComparer.Ordinal).SelectMany(j => new[] { j.Key, j.Value })),
            now - _staleNodeAge,
            WholeSeconds(NodeRecordKept),
            now - RedisText.Microseconds(NodeRecordKept),
            records ? _namespace : "",
            StaleNodesPerHeartbeat).ConfigureAwait(false);
        NamespaceRecorded();
        try
        {
            await RunGenerationDutiesAsync(database, now).ConfigureAwait(false);
            await CheckResetRecordAsync(database, now).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The heartbeat was recorded: failing the call would have the node log it as failed and skip its sweeps and
            // its recurring pass.
            RedisLog.GenerationDutyFailed(_logger, _namespace, exception);
        }
    }

    /// <inheritdoc/>
    public async Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        await RedisScripts.RecordNodeStopped.EvaluateAsync(database, [_keys.Node(node)], now).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The registry's nodes of the namespace: a node whose last heartbeat is older than StaleNodeAge is not returned, also
    /// before a heartbeat removed its registration. Every record names the namespace: no node of a release before
    /// namespaces wrote to this store.
    /// </remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var nodes = await database.SortedSetRangeByScoreAsync(_keys.Nodes, now - _staleNodeAge, double.PositiveInfinity).ConfigureAwait(false);
        var records = await ReadNodesAsync(database, [.. nodes.Select(n => (string)n!)], long.MinValue).ConfigureAwait(false);
        return [.. records.OrderBy(r => r.Node, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The node ids come from the registry's names in byte order, a page at a time by the page-names script, and each
    /// node's record from its hash, read in one more round trip; a node whose last heartbeat is older than StaleNodeAge is
    /// passed over, as <see cref="GetNodesAsync"/> leaves it out. Node ids are compared by Unicode code point, the byte
    /// order of their UTF-8 text. A node registered by a build of the layout before the names' set is not in it until
    /// its next heartbeat.
    /// </remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        return await PageByNameAsync(
            database, now, _keys.NodesByName, after, maxCount, names => ReadNodesAsync(database, names, now - _staleNodeAge), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One ZRANGE of the registry's last rank, its newest entry, as the registry scores each node by its latest
    /// heartbeat; an entry older than StaleNodeAge counts as none, as <see cref="GetNodesAsync"/> leaves it out.
    /// </remarks>
    public async Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var newest = await database.SortedSetRangeByRankWithScoresAsync(_keys.Nodes, -1, -1).ConfigureAwait(false);
        return newest.Length == 0 || (long)newest[0].Score < now - _staleNodeAge ? null : RedisText.Time((long)newest[0].Score);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The nodes seen are two ranges by score, each read in bounded steps: the namespace's heartbeats from
    /// <paramref name="heartbeatSince"/>, and its nodes by their latest sample from <paramref name="sampleSince"/>. Unlike the SQL stores' reads, these read every
    /// node seen in the window, which the deployment's nodes bound, not the page alone; the page is chosen here, and its
    /// records read from their hashes in one more round trip, also those older than StaleNodeAge. Node ids are compared
    /// by Unicode code point, the byte order of their UTF-8 text. A node sampled only by a build of the layout before the
    /// nodes' set is not seen by its samples until it takes another.
    /// </remarks>
    public async Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var beating = await NodesSinceAsync(database, _keys.NodeHeartbeats, heartbeatSince, ct).ConfigureAwait(false);
        var sampled = sampleSince is { } since ? await NodesSinceAsync(database, _keys.NodeSampleNodes, since, ct).ConfigureAwait(false) : [];
        var nodes = beating.Concat(sampled)
            .Where(node => after is null || CompareByCodePoint(node, after) > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(Comparer<string>.Create(CompareByCodePoint))
            .Take(maxCount)
            .ToList();
        var records = (await ReadNodesAsync(database, nodes, long.MinValue).ConfigureAwait(false)).ToDictionary(r => r.Node, StringComparer.Ordinal);
        return [.. nodes.Select(node => new SeenNode { Node = node, Record = records.GetValueOrDefault(node) })];
    }

    /// <summary>
    /// The members of a set of nodes scored by time from <paramref name="since"/>, kept as whole microseconds, read in
    /// <c>ZRANGEBYSCORE ... LIMIT</c> steps of <see cref="SeenNodeStep"/>. A member a write moves on between two steps may
    /// be read twice; the caller reads each node once.
    /// </summary>
    private static async Task<List<string>> NodesSinceAsync(IDatabaseAsync database, RedisKey set, DateTimeOffset since, CancellationToken ct)
    {
        var nodes = new List<string>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var step = await database.SortedSetRangeByScoreAsync(
                set, RedisText.Microseconds(since), double.PositiveInfinity, skip: nodes.Count, take: SeenNodeStep).ConfigureAwait(false);
            nodes.AddRange(step.Select(static node => (string)node!));
            if (step.Length < SeenNodeStep)
            {
                return nodes;
            }
        }
    }

    /// <summary>
    /// The records of the nodes named, in the order given, read from their hashes in one round trip: those whose hash
    /// holds a heartbeat at or after <paramref name="liveSince"/>.
    /// </summary>
    private async Task<IReadOnlyList<NodeRecord>> ReadNodesAsync(IDatabaseAsync database, IReadOnlyList<string> nodes, long liveSince)
    {
        var reads = nodes.Select(n => database.HashGetAllAsync(_keys.Node(n))).ToList();
        var records = new List<NodeRecord>(nodes.Count);
        for (var i = 0; i < nodes.Count; i++)
        {
            var fields = (await reads[i].ConfigureAwait(false)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);
            if (!fields.TryGetValue(NodeFields.Heartbeat, out var text))
            {
                continue;
            }

            var heartbeat = RedisText.ParseInteger(text);
            if (heartbeat < liveSince)
            {
                continue;
            }

            var recurring = RedisText.Unpack(fields.GetValueOrDefault(NodeFields.Recurring, ""));
            records.Add(new NodeRecord
            {
                Node = nodes[i],
                Names = RedisText.Unpack(fields.GetValueOrDefault(NodeFields.Names, "")).Select(n => n!).ToHashSet(StringComparer.Ordinal),
                RecurringJobs = Enumerable.Range(0, recurring.Count / 2).ToDictionary(p => recurring[2 * p]!, p => recurring[(2 * p) + 1]!, StringComparer.Ordinal),
                Namespace = _namespace,
                LastHeartbeatAt = RedisText.Time(heartbeat),
                StoppedAt = fields.TryGetValue(NodeFields.Stopped, out var stopped) ? RedisText.Time(RedisText.ParseInteger(stopped)) : null,
            });
        }

        return records;
    }
}
