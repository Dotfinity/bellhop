using System.Globalization;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The evaluation of alert rules, which reads every namespace of the store, and the register of namespaces it reads.
internal sealed partial class RedisJobStore
{
    // How many entries one read of the enqueued jobs or the heartbeats takes.
    private const int _alertPageSize = 1_000;

    // 1 once this store recorded its namespace in the register of namespaces.
    private int _namespaceRecorded;

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The events are logged by the scripts that make them, in the same step: end-runs logs dead-letters and failed
    /// attempts (one log per attempt number), write-recurring the records of missed instants, and the recurring scripts
    /// each occurrence's start with its lateness. Each log is a store-wide sorted set by position, kept while a rule
    /// version reads it: an evaluation drops what every version reading the log has read past, and a log keeps at most
    /// its latest 100,000 events, so a version that falls that far behind, or is edited away and comes back after that
    /// many, does not alert the oldest. Lost nodes have no log: they are read from each namespace's heartbeats and node
    /// records, which the heartbeat keeps the longest NodeLostAfter and a day after a node's last heartbeat.
    /// </para>
    /// <para>
    /// The store reads the version, then its events and whether their jobs, occurrences and miss records are still
    /// stored, the lost nodes and the condition's subjects, across every namespace the register of namespaces names; one
    /// script then checks the lease and that the version is still as read, and fires, marks and moves the version on in
    /// one step, so a holder that lost the lease changes nothing and two evaluations never deliver an event twice for a
    /// name; when the version moved, the store reads again. Failure rates are counted per job name and minute by the
    /// scripts that end runs, from the first evaluation of a failure rate on, so a window is counted in whole minutes and
    /// may start up to a minute late.
    /// </para>
    /// </remarks>
    public async Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct)
    {
        NotificationEvaluation.Validate(evaluation, nameof(evaluation));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        RequireRepresentable(now, evaluation.Rule.Cooldown, "the cooldown");
        for (var read = 1; ; read++)
        {
            ct.ThrowIfCancellationRequested();
            var call = await EvaluationCallAsync(database, now, leaseToken, evaluation).ConfigureAwait(false);
            var reply = await RedisScripts.EvaluateNotificationRule.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false);
            if (reply.IsNull)
            {
                return null;
            }

            if (!IsStale(reply))
            {
                var parts = (RedisResult[])reply!;
                return new NotificationEvaluationResult
                {
                    Started = (long)parts[0] == 1,
                    Deliveries = [.. ((RedisResult[])parts[1]!).Select(RedisNotificationRecords.Delivery)],
                    More = (long)parts[2] == 1,
                };
            }

            RequireAnotherRead(read, "evaluate the rule");
        }
    }

    /// <summary>
    /// Whether this store's calls still carry the register of namespaces: until its first write of jobs, recurring jobs or
    /// nodes records the namespace there, in that write's own script, as the alert rules read every namespace it names.
    /// </summary>
    private bool RecordsNamespace => Volatile.Read(ref _namespaceRecorded) == 0;

    /// <summary>Adds the register of namespaces to a call's KEYS while <see cref="RecordsNamespace"/>; returns its KEYS position, or 0.</summary>
    private int NamespaceRegistration(ScriptCall call) => RecordsNamespace ? call.Key(_keys.Namespaces) : 0;

    /// <summary>
    /// Notes the namespace recorded once a write's script made its writes, which recorded it if the call carried the
    /// register; a call that failed or must read again leaves the next one to carry it.
    /// </summary>
    private void NamespaceRecorded() => Volatile.Write(ref _namespaceRecorded, 1);

    /// <summary>Appends the alert block Scripts/Parts/alert.lua reads: the notifications hash and the namespace; returns its ARGV position.</summary>
    private int AddAlertBlock(ScriptCall call)
    {
        var block = call.Add(call.Key(_keys.Notifications));
        call.Add(_namespace);
        return block;
    }

    /// <summary>Reads what the evaluation fires for, and builds the evaluate script's call.</summary>
    private async Task<ScriptCall> EvaluationCallAsync(IDatabase database, long now, string leaseToken, NotificationEvaluation evaluation)
    {
        var rule = evaluation.Rule;
        var call = new ScriptCall();
        foreach (var key in _keys.NotificationKeys)
        {
            call.Key(key);
        }

        call.Key(_keys.AlertVersions);
        var watchesEvents = NotificationEvaluation.WatchesEvents(rule.Trigger);
        var field = VersionField(rule);
        var stored = watchesEvents ? (string?)await database.HashGetAsync(_keys.AlertVersions, field).ConfigureAwait(false) : null;
        // An entry no store would record names no keys of a namespace, so it is passed over rather than read under.
        var namespaces = (await database.SetMembersAsync(_keys.Namespaces).ConfigureAwait(false))
            .Select(n => (string)n!)
            .Where(StoreNamespace.IsValid)
            .Order(StringComparer.Ordinal)
            .ToList();
        var lostAt = now - RedisText.Microseconds(evaluation.NodeLostAfter);

        call.Add(leaseToken);
        call.Add(watchesEvents ? "events" : "conditions");
        call.Add(field);
        call.Add(stored ?? "");
        call.Add(rule.Name);
        call.Add(now + RedisText.Microseconds(rule.Cooldown));
        call.Add(evaluation.MaxDeliveriesPerCooldown);
        call.Add(evaluation.MaxFirings);
        call.Add(lostAt);
        call.Add(rule.Trigger == NotificationTrigger.FailureRate ? "1" : "");

        var logs = watchesEvents ? Logs(rule) : [];
        var version = stored is null ? null : StoredVersion.Parse(stored);
        call.Add(logs.Count);
        foreach (var (slot, log) in logs)
        {
            call.Add(slot);
            call.Add(call.Key(_keys.AlertEvents(log)));
            call.Add(call.Key(_keys.AlertReaders(log)));
            call.Add(call.Key(_keys.AlertMarks(log)));
            if (version is null)
            {
                call.Add(0);
                call.Add(0);
                continue;
            }

            var after = slot == "e" ? version.Events : version.Starts;
            var (reached, events) = await ReadEventsAsync(database, log, after, rule, evaluation.MaxFirings).ConfigureAwait(false);
            call.Add(reached);
            call.Add(events.Count);
            foreach (var (position, fires, subject) in events)
            {
                call.Add(position);
                call.Add(fires ? "1" : "");
                call.Add(subject);
            }
        }

        if (version is not null && rule.Trigger == NotificationTrigger.NodeLost)
        {
            await AddLostNodesAsync(call, database, namespaces, version, now, lostAt, evaluation.MaxFirings).ConfigureAwait(false);
        }
        else
        {
            call.Add("0");
        }

        // RecurringLate's condition runs after its events, but not in the evaluation that starts its version.
        var subjects = NotificationEvaluation.WatchesConditions(rule.Trigger) && !(watchesEvents && version is null)
            ? await ConditionSubjectsAsync(database, namespaces, rule, now).ConfigureAwait(false)
            : [];
        call.Add(subjects.Count);
        foreach (var subject in subjects)
        {
            call.Add(subject);
        }

        return call;
    }

    /// <summary>
    /// Reads up to <paramref name="maxCount"/> events of the log after <paramref name="after"/>, each with whether it fires:
    /// its job, miss record and occurrence are still stored, and an occurrence's start was later than the tolerance.
    /// Returns the position the version reaches: the last event read when the page is full, else the latest position given
    /// to any event before the read, below which every event was read.
    /// </summary>
    private async Task<(long Reached, List<(long Position, bool Fires, string Subject)> Events)> ReadEventsAsync(
        IDatabase database, string log, long after, NotificationRule rule, int maxCount)
    {
        // The latest position is read first: an event that takes a later one is read by the next evaluation.
        var present = database.HashGetAsync(_keys.Notifications, "events");
        var range = database.SortedSetRangeByScoreAsync(_keys.AlertEvents(log), after, double.PositiveInfinity, Exclude.Start, take: maxCount);
        var latest = await present.ConfigureAwait(false);
        var members = await range.ConfigureAwait(false);

        var checks = new List<(long Position, string Subject, Task<RedisValue> Job, Task<RedisValue>? Record, long Lateness)>(members.Length);
        foreach (var member in members)
        {
            var parts = ((string)member!).Split(':', log == AlertLogs.Misses ? 4 : log == AlertLogs.Starts ? 6 : 3);
            var position = RedisText.ParseInteger(parts[0]);

            // An event of a namespace no store would record is read past, firing nothing; its subject is its last part.
            if (!StoreNamespace.IsValid(parts[1]))
            {
                checks.Add((position, parts[^1], Task.FromResult(RedisValue.Null), null, 0));
                continue;
            }

            var keys = new RedisKeys(_keyPrefix, parts[1]);
            checks.Add(log switch
            {
                AlertLogs.Misses => (position, parts[3], database.HashGetAsync(keys.MissRecords, parts[2]), null, 0),
                AlertLogs.Starts => (
                    position,
                    parts[5],
                    database.HashGetAsync(keys.Job(parts[2]), RedisJobFields.Sequence),
                    database.HashGetAsync(keys.Occurrences(parts[5]), parts[3]),
                    RedisText.ParseInteger(parts[4])),
                _ => (position, parts[2], database.HashGetAsync(keys.Job(parts[2]), RedisJobFields.Sequence), null, 0),
            });
        }

        var events = new List<(long, bool, string)>(checks.Count);
        foreach (var (position, subject, job, record, lateness) in checks)
        {
            var fires = !(await job.ConfigureAwait(false)).IsNull
                && (record is null || !(await record.ConfigureAwait(false)).IsNull)
                && (log != AlertLogs.Starts || lateness * TimeSpan.TicksPerMicrosecond > rule.Tolerance!.Value.Ticks);
            events.Add((position, fires, subject));
        }

        var reached = events.Count == maxCount
            ? events[^1].Item1
            : Math.Max(after, Math.Max(latest.IsNull ? 0 : RedisText.ParseInteger((string)latest!), events.Count == 0 ? 0 : events[^1].Item1));
        return (reached, events);
    }

    /// <summary>
    /// Appends the lost nodes after the version's point, by heartbeat, node and namespace, at most
    /// <paramref name="maxCount"/>: every namespace's nodes whose latest heartbeat is at or before
    /// <paramref name="lostAt"/> and that recorded no clean stop after it; and the point the version reaches.
    /// </summary>
    private async Task AddLostNodesAsync(
        ScriptCall call, IDatabase database, IReadOnlyList<string> namespaces, StoredVersion version, long now, long lostAt, int maxCount)
    {
        var lost = new List<(long At, string Node, string Namespace)>();
        if (lostAt >= version.NodesAt)
        {
            foreach (var name in namespaces)
            {
                lost.AddRange(await ReadLostNodesAsync(database, new RedisKeys(_keyPrefix, name), name, version, lostAt, maxCount).ConfigureAwait(false));
            }
        }

        var taken = lost
            .OrderBy(n => n.At)
            .ThenBy(n => n.Node, StringComparer.Ordinal)
            .ThenBy(n => n.Namespace, StringComparer.Ordinal)
            .Take(maxCount)
            .ToList();
        var (at, after) = taken.Count == maxCount
            ? (taken[^1].At, taken[^1].Node)
            : lostAt >= version.NodesAt ? (lostAt, "") : (version.NodesAt, version.NodesNode);

        call.Add("1");
        call.Add(call.Key(_keys.AlertMarks(AlertLogs.Nodes)));
        call.Add(now - RedisText.Microseconds(NodeRecord.KeptFor));
        call.Add(at);
        call.Add(after);
        call.Add(taken.Count);
        foreach (var node in taken)
        {
            call.Add(string.Create(CultureInfo.InvariantCulture, $"{node.Namespace}:{node.Node}@{node.At}"));
            call.Add(node.At);
            call.Add(node.Node);
        }
    }

    /// <summary>
    /// One namespace's lost nodes after the version's point, by heartbeat and node, at most <paramref name="maxCount"/>,
    /// from the heartbeats kept after the registry let a node go and the node records that say whether it stopped cleanly.
    /// </summary>
    private static async Task<List<(long At, string Node, string Namespace)>> ReadLostNodesAsync(
        IDatabase database, RedisKeys keys, string name, StoredVersion version, long lostAt, int maxCount)
    {
        var lost = new List<(long, string, string)>();
        for (var skip = 0; lost.Count < maxCount; skip += _alertPageSize)
        {
            var page = await database.SortedSetRangeByScoreWithScoresAsync(keys.NodeHeartbeats, version.NodesAt, lostAt, skip: skip, take: _alertPageSize)
                .ConfigureAwait(false);
            var candidates = page
                .Select(e => (At: (long)e.Score, Node: (string)e.Element!))
                .Where(e => e.At > version.NodesAt || (version.NodesNode.Length > 0 && string.CompareOrdinal(e.Node, version.NodesNode) > 0))
                .Select(e => (e.At, e.Node, Stopped: database.HashGetAsync(keys.Node(e.Node), NodeFields.Stopped)))
                .ToList();
            foreach (var (at, node, stopped) in candidates)
            {
                if ((await stopped.ConfigureAwait(false)).IsNull && lost.Count < maxCount)
                {
                    lost.Add((at, node, name));
                }
            }

            if (page.Length < _alertPageSize)
            {
                break;
            }
        }

        return lost;
    }

    /// <summary>The logs a rule that watches events reads, each with the position of its version it moves: 'e' its events, 's' its starts.</summary>
    private static List<(string Slot, string Log)> Logs(NotificationRule rule) => rule.Trigger switch
    {
        NotificationTrigger.DeadLettered => [("e", AlertLogs.DeadLetters)],
        NotificationTrigger.RepeatedFailures => [("e", AlertLogs.Failures((int)rule.Threshold!.Value))],
        NotificationTrigger.RecurringLate => [("e", AlertLogs.Misses), ("s", AlertLogs.Starts)],
        _ => [],
    };

    /// <summary>
    /// The field of a rule version in the versions hash: its name, trigger, threshold and tolerance, packed, which identify
    /// it, compared exactly.
    /// </summary>
    private static string VersionField(NotificationRule rule) => RedisText.Pack(
        rule.Name,
        RedisText.Integer((int)rule.Trigger),
        rule.Threshold?.ToString("R", CultureInfo.InvariantCulture),
        rule.Tolerance is { } tolerance ? RedisText.Integer(tolerance.Ticks) : null);

    /// <summary>A rule version as stored: how far it has read its events, its occurrence starts and its lost nodes.</summary>
    private sealed record StoredVersion(long Events, long Starts, long NodesAt, string NodesNode)
    {
        /// <summary>A version's record: its id, events and starts positions, and the heartbeat and node of its lost nodes, separated by colons.</summary>
        /// <exception cref="FormatException">The record is not one the store writes.</exception>
        public static StoredVersion Parse(string record)
        {
            var parts = record.Split(':', 5);
            if (parts.Length != 5)
            {
                throw new FormatException("A stored notification rule version is not a record the store writes.");
            }

            return new StoredVersion(RedisText.ParseInteger(parts[1]), RedisText.ParseInteger(parts[2]), RedisText.ParseInteger(parts[3]), parts[4]);
        }
    }
}
