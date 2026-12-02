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

    /// <inheritdoc/>
    /// <remarks>
    /// The node's registration is the registry's entry scored by the heartbeat's time; the heartbeat also removes every
    /// registration older than StaleNodeAge, so any node's heartbeat lets a stopped node go, and a node let go during a
    /// long pause registers again with its next heartbeat. On a worker node the call then runs the duties of the generation
    /// marker, as a claim does, and, while the node remembers a reset it detected, checks the reset record: writes it
    /// again when it is missing or holds an older reset, and forgets the reset once it is acknowledged. A duty that fails
    /// is logged (GenerationDutyFailed) and does not fail the recorded heartbeat, and the next call runs it again.
    /// </remarks>
    public async Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        // A reset may have emptied the register of namespaces, so every heartbeat records it again while reconciling.
        var records = RecordsNamespace || _readiness.State == RedisStoreState.Reconciling;
        RedisKey[] keys = records
            ? [_keys.Nodes, _keys.NodeHeartbeats, _keys.Node(heartbeat.Node), _keys.Namespaces]
            : [_keys.Nodes, _keys.NodeHeartbeats, _keys.Node(heartbeat.Node)];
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
            records ? _namespace : "").ConfigureAwait(false);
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
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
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
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        var nodes = await database.SortedSetRangeByScoreAsync(_keys.Nodes, now - _staleNodeAge, double.PositiveInfinity).ConfigureAwait(false);
        var reads = nodes.Select(n => database.HashGetAllAsync(_keys.Node((string)n!))).ToList();
        var records = new List<NodeRecord>();
        for (var i = 0; i < nodes.Length; i++)
        {
            var fields = (await reads[i].ConfigureAwait(false)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);
            if (!fields.TryGetValue(NodeFields.Heartbeat, out var heartbeat))
            {
                continue;
            }

            var recurring = RedisText.Unpack(fields.GetValueOrDefault(NodeFields.Recurring, ""));
            records.Add(new NodeRecord
            {
                Node = (string)nodes[i]!,
                Names = RedisText.Unpack(fields.GetValueOrDefault(NodeFields.Names, "")).Select(n => n!).ToHashSet(StringComparer.Ordinal),
                RecurringJobs = Enumerable.Range(0, recurring.Count / 2).ToDictionary(p => recurring[2 * p]!, p => recurring[(2 * p) + 1]!, StringComparer.Ordinal),
                Namespace = _namespace,
                LastHeartbeatAt = RedisText.Time(RedisText.ParseInteger(heartbeat)),
                StoppedAt = fields.TryGetValue(NodeFields.Stopped, out var stopped) ? RedisText.Time(RedisText.ParseInteger(stopped)) : null,
            });
        }

        return [.. records.OrderBy(r => r.Node, StringComparer.Ordinal)];
    }
}
