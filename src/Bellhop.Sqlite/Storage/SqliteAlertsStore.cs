using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using static Bellhop.Sqlite.Storage.SqliteJobStore;

namespace Bellhop.Sqlite.Storage;

/// <summary>
/// The SQLite store's notification lease, published rules and deliveries, with the cooldowns and digests a rule's
/// firing decides. They are the whole store's, across every namespace. Every decision about time is made by the store's
/// clock.
/// </summary>
/// <remarks>
/// <para>
/// The lease is one row. Every write under the lease reads that row first, held under the writer's token and unexpired,
/// and writes only then, in one write transaction. SQLite has one writer at a time, so the check and the write are one
/// step against every take, renewal, release and other lease-checked write: what the PostgreSQL store's FOR SHARE and
/// FOR UPDATE locks of the lease row give, the write transaction gives here. A firing, an evaluation and a digest pass
/// so take turns with each other and with the sender's writes, and two firings at once never both see room under a cap.
/// </para>
/// <para>
/// Reads need no transaction: each is one statement, which SQLite reads from one snapshot.
/// </para>
/// </remarks>
internal sealed class SqliteAlertsStore
{
    private readonly SqliteJobStore _store;
    private readonly SqliteRuleEvaluator _evaluator;
    private readonly string _heldLease;
    private readonly string _leaseHeld;
    private readonly string _takeLease;
    private readonly string _renewLease;
    private readonly string _releaseLease;
    private readonly string _getLease;
    private readonly string _readCooldowns;
    private readonly string _openRuleCooldown;
    private readonly string _countInRuleCooldown;
    private readonly string _createRuleDelivery;
    private readonly string _endedRuleCooldowns;
    private readonly string _createDigests;
    private readonly string _deleteRuleCooldowns;
    private readonly string _upsertRuleSet;
    private readonly string _deleteRules;
    private readonly string _insertRule;
    private readonly string _getRules;
    private readonly string _createDelivery;
    private readonly string _updateDelivery;
    private readonly string _getDeliveries;
    private readonly string _getDueDeliveries;
    private readonly string _getLatestDeliveries;
    private readonly string _getLatestDeliveriesInState;
    private readonly string _rulePublished;
    private readonly string _pendingTest;
    private readonly string _createTest;

    public SqliteAlertsStore(SqliteJobStore store, SqliteStoreSql sql, string tablePrefix, ILogger logger)
    {
        _store = store;
        var lease = sql.NotificationLease;
        var deliveries = sql.NotificationDeliveries;
        var cooldowns = sql.NotificationRuleCooldowns;
        var pending = SqliteStoreSql.Number(NotificationDeliveryState.Pending);
        var inserted = "rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node, next_attempt_at";

        _heldLease = $"SELECT node FROM {lease} WHERE id = 1 AND token = @token AND expires_at >= @now";

        _leaseHeld = $"SELECT EXISTS (SELECT 1 FROM {lease} WHERE id = 1 AND expires_at >= @now)";

        _takeLease = $"""
            INSERT INTO {lease} (id, token, node, expires_at) VALUES (1, @token, @node, @expires_at)
            ON CONFLICT (id) DO UPDATE SET token = excluded.token, node = excluded.node, expires_at = excluded.expires_at
            """;

        _renewLease = $"""
            UPDATE {lease} SET expires_at = max(expires_at, @expires_at)
            WHERE id = 1 AND token = @token AND expires_at >= @now
            RETURNING expires_at
            """;

        _releaseLease = $"DELETE FROM {lease} WHERE id = 1 AND token = @token";

        _getLease = $"SELECT token, node, expires_at FROM {lease} WHERE id = 1 AND expires_at >= @now";

        // Always one row.
        _readCooldowns = $"""
            SELECT {SubjectCooldownOpen(sql, "@rule", "@subject")}, c.id, c.created_pending
            FROM (SELECT 1) AS one
            LEFT JOIN ({OpenRuleCooldown(sql, "@rule")}) AS c ON 1
            """;

        _openRuleCooldown = $"""
            INSERT INTO {cooldowns} (rule, opened_at, ends_at, created_pending)
            VALUES (@rule, @now, @now + @cooldown_ticks, 1)
            RETURNING id
            """;

        _countInRuleCooldown = $"UPDATE {cooldowns} SET created_pending = created_pending + 1 WHERE id = @id";

        // A null @cooldown_ticks, for a suppressed delivery, leaves cooldown_ends_at null: it opens no subject cooldown.
        _createRuleDelivery = $"""
            INSERT INTO {deliveries} ({inserted}, cooldown_ends_at, rule_cooldown, is_capped)
            VALUES (@rule, @subject, @state, 0, 0, 0, @now, @now, @node, @now, @now + @cooldown_ticks, @rule_cooldown, @is_capped)
            RETURNING {DeliveryColumns(string.Empty)}
            """;

        _endedRuleCooldowns = $"""
            SELECT c.id
            FROM {cooldowns} AS c
            WHERE c.ends_at <= @now
                AND NOT EXISTS (SELECT 1 FROM {deliveries} AS p WHERE p.state = {pending} AND p.rule_cooldown = c.id)
            ORDER BY c.id
            """;

        // One digest per ended rule cooldown with a capped delivery, inserted in the rule cooldowns' order, so their ids
        // follow it. The subjects are the first MaxSubjects in the order each was first capped.
        _createDigests = $"""
            WITH ended AS (
                SELECT c.id, c.rule FROM {cooldowns} AS c WHERE c.id IN (SELECT value FROM json_each(@ended))
            ),
            subjects AS (
                SELECT x.rule_cooldown, x.subject, count(*) AS deliveries, min(x.id) AS first_id
                FROM {deliveries} AS x
                WHERE x.is_capped = 1 AND x.rule_cooldown IN (SELECT e.id FROM ended AS e)
                GROUP BY x.rule_cooldown, x.subject
            ),
            ranked AS (
                SELECT g.rule_cooldown, g.subject, g.deliveries, g.first_id,
                    row_number() OVER (PARTITION BY g.rule_cooldown ORDER BY g.first_id) AS place
                FROM subjects AS g
            ),
            digests AS (
                SELECT r.rule_cooldown, sum(r.deliveries) AS deliveries, count(*) AS subject_count,
                    json_group_array(r.subject ORDER BY r.first_id) FILTER (WHERE r.place <= {NotificationDigest.MaxSubjects}) AS subjects
                FROM ranked AS r
                GROUP BY r.rule_cooldown
            )
            INSERT INTO {deliveries} ({inserted}, digest_deliveries, digest_subject_count, digest_subjects)
            SELECT e.rule, @subject, {pending}, 0, 1, 0, @now, @now, @node, @now, g.deliveries, g.subject_count, g.subjects
            FROM digests AS g
            JOIN ended AS e ON e.id = g.rule_cooldown
            ORDER BY e.id
            RETURNING {DeliveryColumns(string.Empty)}
            """;

        _deleteRuleCooldowns = $"DELETE FROM {cooldowns} WHERE id IN (SELECT value FROM json_each(@ended))";

        _upsertRuleSet = $"""
            INSERT INTO {sql.NotificationRuleSet} (id, node, published_at) VALUES (1, @node, @now)
            ON CONFLICT (id) DO UPDATE SET node = excluded.node, published_at = excluded.published_at
            """;

        _deleteRules = $"DELETE FROM {sql.NotificationRules}";

        _insertRule = $"""
            INSERT INTO {sql.NotificationRules} (name, "trigger", channel, threshold, window_ticks, tolerance_ticks, template,
                cooldown_ticks, origin, overrides_configuration)
            VALUES (@name, @trigger, @channel, @threshold, @window_ticks, @tolerance_ticks, @template, @cooldown_ticks, @origin,
                @overrides)
            """;

        // One statement, so the publisher and the rules are read from one snapshot.
        _getRules = $"""
            SELECT s.node, s.published_at, r.name, r."trigger", r.channel, r.threshold, r.window_ticks, r.tolerance_ticks,
                r.template, r.cooldown_ticks, r.origin, r.overrides_configuration
            FROM {sql.NotificationRuleSet} AS s
            LEFT JOIN {sql.NotificationRules} AS r ON 1
            WHERE s.id = 1
            """;

        _createDelivery = $"""
            INSERT INTO {deliveries} ({inserted})
            VALUES (@rule, @subject, @state, @is_test, @is_digest, 0, @now, @now, @node, @now)
            RETURNING {DeliveryColumns(string.Empty)}
            """;

        // A null @next_attempt_at, for a delivery that is no longer pending, keeps the due time it had.
        _updateDelivery = $"""
            UPDATE {deliveries}
            SET state = @state, attempts = @attempts, updated_at = @now, node = @node,
                next_attempt_at = coalesce(@next_attempt_at, next_attempt_at), last_error = coalesce(@last_error, last_error)
            WHERE id = @id AND state = {pending}
            RETURNING {DeliveryColumns(string.Empty)}
            """;

        _getDeliveries = $"""
            SELECT {DeliveryColumns("d.")}
            FROM {deliveries} AS d
            WHERE d.id > @after
            ORDER BY d.id
            LIMIT @max_count
            """;

        // The state is written out, not a parameter, so SQLite uses the partial index of the pending deliveries.
        _getDueDeliveries = $"""
            SELECT {DeliveryColumns("d.")}
            FROM {deliveries} AS d
            WHERE d.state = {pending} AND d.next_attempt_at <= @now
            ORDER BY d.next_attempt_at, d.id
            LIMIT @max_count
            """;

        _getLatestDeliveries = $"""
            SELECT {DeliveryColumns("d.")}
            FROM {deliveries} AS d
            ORDER BY d.id DESC
            LIMIT @max_count
            """;

        _getLatestDeliveriesInState = $"""
            SELECT {DeliveryColumns("d.")}
            FROM {deliveries} AS d
            WHERE d.state = @state
            ORDER BY d.id DESC
            LIMIT @max_count
            """;

        _rulePublished = $"SELECT EXISTS (SELECT 1 FROM {sql.NotificationRules} WHERE name = @rule)";

        _pendingTest = $"""
            SELECT {DeliveryColumns("d.")}
            FROM {deliveries} AS d
            WHERE d.state = {pending} AND d.is_test = 1 AND d.rule = @rule
            ORDER BY d.id
            LIMIT 1
            """;

        _createTest = $"""
            INSERT INTO {deliveries} ({inserted})
            VALUES (@rule, @subject, {pending}, 1, 0, 0, @now, @now, @node, @now)
            RETURNING {DeliveryColumns(string.Empty)}
            """;

        _evaluator = new SqliteRuleEvaluator(sql, tablePrefix, DecideRuleDeliveryAsync, logger);
    }

    /// <summary>
    /// Whether the subject cooldown of a rule and subject, both SQL expressions, is open, as 0 or 1: only the latest
    /// delivery that opened one can be, as a firing opens one only when none is open, and it is open while that delivery
    /// is pending, or sent and its end is later than <c>@now</c>.
    /// </summary>
    public static string SubjectCooldownOpen(SqliteStoreSql sql, string rule, string subject) => $"""
        coalesce((
            SELECT o.state = {SqliteStoreSql.Number(NotificationDeliveryState.Pending)}
                OR (o.state = {SqliteStoreSql.Number(NotificationDeliveryState.Sent)} AND o.cooldown_ends_at > @now)
            FROM {sql.NotificationDeliveries} AS o
            WHERE o.rule = {rule} AND o.subject = {subject} AND o.cooldown_ends_at IS NOT NULL
            ORDER BY o.id DESC
            LIMIT 1), 0)
        """;

    /// <summary>
    /// The rule's open rule cooldown, its id and created_pending, as at most one row: only a rule's latest rule cooldown can
    /// be open, while its end is later than <c>@now</c> or a delivery created Pending in it is still pending.
    /// </summary>
    public static string OpenRuleCooldown(SqliteStoreSql sql, string rule) => $"""
        SELECT c.id, c.created_pending
        FROM (
            SELECT r.id, r.ends_at, r.created_pending
            FROM {sql.NotificationRuleCooldowns} AS r
            WHERE r.rule = {rule}
            ORDER BY r.id DESC
            LIMIT 1
        ) AS c
        WHERE c.ends_at > @now
            OR EXISTS (SELECT 1 FROM {sql.NotificationDeliveries} AS p
                WHERE p.state = {SqliteStoreSql.Number(NotificationDeliveryState.Pending)} AND p.rule_cooldown = c.id)
        """;

    public Task<NotificationLease?> TakeLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<NotificationLease?>(async scope =>
        {
            await using (var held = scope.Command(_leaseHeld))
            {
                if (await ReadSingleAsync(held, static r => r.GetBoolean(0), ct).ConfigureAwait(false))
                {
                    return null;
                }
            }

            RequireLeaseFits(scope.Now, leaseDuration, nameof(leaseDuration));
            var token = (await _store.NextCounterAsync(scope, SqliteStoreSql.LeaseTokensCounter, 1, ct).ConfigureAwait(false))
                .ToString("D19", CultureInfo.InvariantCulture);
            var expiresAt = scope.Now + leaseDuration;
            await using var command = scope.Command(_takeLease);
            Add(command.Parameters, "token", SqliteType.Text, token);
            Add(command.Parameters, "node", SqliteType.Text, node);
            AddTime(command.Parameters, "expires_at", expiresAt);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new NotificationLease(token, node, expiresAt);
        }, ct);
    }

    public Task<DateTimeOffset?> RenewLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<DateTimeOffset?>(async scope =>
        {
            RequireLeaseFits(scope.Now, leaseDuration, nameof(leaseDuration));
            await using var command = scope.Command(_renewLease);
            Add(command.Parameters, "token", SqliteType.Text, leaseToken);
            AddTime(command.Parameters, "expires_at", scope.Now + leaseDuration);
            return await ReadFirstValueAsync(command, static r => ReadTime(r, 0), ct).ConfigureAwait(false);
        }, ct);
    }

    public Task<bool> ReleaseLeaseAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync(async scope =>
        {
            await using var command = scope.Command(_releaseLease);
            Add(command.Parameters, "token", SqliteType.Text, leaseToken);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, ct);
    }

    public Task<NotificationLease?> GetLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return _store.ReadAsync(async connection =>
        {
            await using var command = _store.Command(_getLease, connection);
            AddTime(command.Parameters, "now", _store.Now());
            return await ReadFirstAsync(command, ReadLease, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <remarks>One write transaction: the lease is checked first, and none of the rules is written when it is not held.</remarks>
    public Task<bool> PublishRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        PublishedNotificationRule.ValidateAll(rules, nameof(rules));
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync(async scope =>
        {
            if (await HolderAsync(scope, leaseToken, ct).ConfigureAwait(false) is not { } node)
            {
                return false;
            }

            await using (var command = scope.Command(_upsertRuleSet))
            {
                Add(command.Parameters, "node", SqliteType.Text, node);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var command = scope.Command(_deleteRules))
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var insert = scope.Command(_insertRule);
            foreach (var published in rules)
            {
                var rule = published.Rule;
                var p = insert.Parameters;
                p.Clear();
                Add(p, "name", SqliteType.Text, rule.Name);
                Add(p, "trigger", SqliteType.Integer, (long)rule.Trigger);
                Add(p, "channel", SqliteType.Text, rule.Channel);
                Add(p, "threshold", SqliteType.Real, rule.Threshold);
                Add(p, "window_ticks", SqliteType.Integer, rule.Window?.Ticks);
                Add(p, "tolerance_ticks", SqliteType.Integer, rule.Tolerance?.Ticks);
                Add(p, "template", SqliteType.Text, rule.Template);
                Add(p, "cooldown_ticks", SqliteType.Integer, rule.Cooldown.Ticks);
                Add(p, "origin", SqliteType.Integer, (long)published.Origin);
                AddFlag(p, "overrides", published.OverridesConfiguration);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return true;
        }, ct);
    }

    public Task<NotificationRuleSet?> GetRulesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return _store.ReadAsync(async connection =>
        {
            await using var command = _store.Command(_getRules, connection);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            (string Node, DateTimeOffset PublishedAt)? publisher = null;
            var rules = new List<PublishedNotificationRule>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                publisher ??= (reader.GetString(0), ReadTime(reader, 1));
                if (reader.IsDBNull(2))
                {
                    continue;
                }

                var rule = new NotificationRule
                {
                    Name = reader.GetString(2),
                    Trigger = (NotificationTrigger)reader.GetInt32(3),
                    Channel = reader.GetString(4),
                    Threshold = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    Window = reader.IsDBNull(6) ? null : TimeSpan.FromTicks(reader.GetInt64(6)),
                    Tolerance = reader.IsDBNull(7) ? null : TimeSpan.FromTicks(reader.GetInt64(7)),
                    Template = ReadText(reader, 8),
                    Cooldown = TimeSpan.FromTicks(reader.GetInt64(9)),
                };
                rules.Add(new PublishedNotificationRule(rule, (NotificationRuleOrigin)reader.GetInt32(10), reader.GetBoolean(11)));
            }

            // Sorted here: SQLite's byte order of UTF-8 differs from ordinal order for some characters.
            return publisher is { } found
                ? new NotificationRuleSet(found.Node, found.PublishedAt, [.. rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal)])
                : null;
        }, ct);
    }

    public Task<NotificationDelivery?> CreateDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct)
    {
        NewNotificationDelivery.Validate(delivery, nameof(delivery));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<NotificationDelivery?>(async scope =>
        {
            if (await HolderAsync(scope, leaseToken, ct).ConfigureAwait(false) is not { } node)
            {
                return null;
            }

            await using var command = scope.Command(_createDelivery);
            var p = command.Parameters;
            Add(p, "rule", SqliteType.Text, delivery.Rule);
            Add(p, "subject", SqliteType.Text, delivery.Subject);
            Add(p, "state", SqliteType.Integer, (long)delivery.State);
            AddFlag(p, "is_test", delivery.IsTest);
            AddFlag(p, "is_digest", delivery.IsDigest);
            Add(p, "node", SqliteType.Text, node);
            return await ReadFirstAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <remarks>
    /// One write transaction: the lease is checked first, and the decision reads every firing, digest pass and send
    /// outcome committed before; none of those can commit until this one does.
    /// </remarks>
    public Task<NotificationDelivery?> CreateRuleDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct)
    {
        NotificationFiring.Validate(firing, nameof(firing));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<NotificationDelivery?>(async scope =>
            await HolderAsync(scope, leaseToken, ct).ConfigureAwait(false) is { } node
                ? await DecideRuleDeliveryAsync(scope, node, firing, ct).ConfigureAwait(false)
                : null,
            ct);
    }

    /// <remarks>One write transaction: the lease is checked first, as for a firing, and the evaluation's reads and writes follow.</remarks>
    public Task<NotificationEvaluationResult?> EvaluateRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct)
    {
        NotificationEvaluation.Validate(evaluation, nameof(evaluation));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<NotificationEvaluationResult?>(async scope =>
            await HolderAsync(scope, leaseToken, ct).ConfigureAwait(false) is { } node
                ? await _evaluator.EvaluateAsync(scope, node, evaluation, ct).ConfigureAwait(false)
                : null,
            ct);
    }

    /// <remarks>
    /// One write transaction: the lease is checked first, as for a firing; then the ended rule cooldowns are read, their
    /// digests inserted and the cooldowns deleted, so a rule cooldown is digested once.
    /// </remarks>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateDigestsAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<IReadOnlyList<NotificationDelivery>?>(async scope =>
        {
            if (await HolderAsync(scope, leaseToken, ct).ConfigureAwait(false) is not { } node)
            {
                return null;
            }

            IReadOnlyList<long> ended;
            await using (var command = scope.Command(_endedRuleCooldowns))
            {
                ended = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            if (ended.Count == 0)
            {
                return [];
            }

            var endedJson = SqliteJson.Numbers(ended);
            IReadOnlyList<NotificationDelivery> digests;
            await using (var command = scope.Command(_createDigests))
            {
                Add(command.Parameters, "ended", SqliteType.Text, endedJson);
                Add(command.Parameters, "subject", SqliteType.Text, NotificationDelivery.DigestSubject);
                Add(command.Parameters, "node", SqliteType.Text, node);
                digests = await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
            }

            await using (var command = scope.Command(_deleteRuleCooldowns))
            {
                Add(command.Parameters, "ended", SqliteType.Text, endedJson);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // RETURNING promises no order; the ids follow the rule cooldowns'.
            return [.. digests.OrderBy(d => d.Id)];
        }, ct);
    }

    public Task<NotificationDelivery?> UpdateDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        NotificationDeliveryUpdate.Validate(update, nameof(update));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return _store.WriteAsync<NotificationDelivery?>(async scope =>
        {
            if (await HolderAsync(scope, leaseToken, ct).ConfigureAwait(false) is not { } node)
            {
                return null;
            }

            DateTimeOffset? nextAttemptAt = null;
            if (update.State == NotificationDeliveryState.Pending)
            {
                if (update.RetryAfter > DateTimeOffset.MaxValue - scope.Now)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(update), update.RetryAfter, "The store's time plus the retry delay is not a representable time.");
                }

                nextAttemptAt = scope.Now + update.RetryAfter;
            }

            await using var command = scope.Command(_updateDelivery);
            var p = command.Parameters;
            Add(p, "id", SqliteType.Integer, update.Id);
            Add(p, "state", SqliteType.Integer, (long)update.State);
            Add(p, "attempts", SqliteType.Integer, update.Attempts);
            Add(p, "node", SqliteType.Text, node);
            AddTime(p, "next_attempt_at", nextAttemptAt);
            Add(p, "last_error", SqliteType.Text, update.LastError);
            return await ReadFirstAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyList<NotificationDelivery>> GetDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return _store.ReadAsync(async connection =>
        {
            await using var command = _store.Command(_getDeliveries, connection);
            Add(command.Parameters, "after", SqliteType.Integer, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyList<NotificationDelivery>> GetDueDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return _store.ReadAsync(async connection =>
        {
            await using var command = _store.Command(_getDueDeliveries, connection);
            AddTime(command.Parameters, "now", _store.Now());
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <remarks>
    /// One write transaction, needing no lease, so two requests take turns: the second finds the test delivery the first
    /// created. It creates one only when the rule is published under exactly that name and none of its test deliveries is
    /// pending.
    /// </remarks>
    public Task<NotificationDelivery?> RequestTestAsync(string rule, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        // No published rule holds a NUL or an unpaired surrogate, which UTF-8 text would turn into another name: no rule
        // has this name, as the in-memory store finds.
        if (StoreText.FindProblem(rule, int.MaxValue, allowBlank: true) is not null)
        {
            return Task.FromResult<NotificationDelivery?>(null);
        }

        return _store.WriteAsync<NotificationDelivery?>(async scope =>
        {
            await using (var published = scope.Command(_rulePublished))
            {
                Add(published.Parameters, "rule", SqliteType.Text, rule);
                if (!await ReadSingleAsync(published, static r => r.GetBoolean(0), ct).ConfigureAwait(false))
                {
                    return null;
                }
            }

            await using (var existing = scope.Command(_pendingTest))
            {
                Add(existing.Parameters, "rule", SqliteType.Text, rule);
                if (await ReadFirstAsync(existing, ReadDelivery, ct).ConfigureAwait(false) is { } pending)
                {
                    return pending;
                }
            }

            await using var command = scope.Command(_createTest);
            Add(command.Parameters, "rule", SqliteType.Text, rule);
            Add(command.Parameters, "subject", SqliteType.Text, NotificationDelivery.TestSubject);
            Add(command.Parameters, "node", SqliteType.Text, node);
            return await ReadFirstAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyList<NotificationDelivery>> GetLatestDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return _store.ReadAsync(async connection =>
        {
            await using var command = _store.Command(state is null ? _getLatestDeliveries : _getLatestDeliveriesInState, connection);
            Add(command.Parameters, "state", SqliteType.Integer, (long?)state);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// The columns of a delivery in the order <see cref="ReadDelivery"/> reads them, each after <paramref name="alias"/>
    /// (a table alias with its dot, or empty for a RETURNING clause).
    /// </summary>
    private static string DeliveryColumns(string alias) =>
        $"{alias}id, {alias}rule, {alias}subject, {alias}state, {alias}is_test, {alias}is_digest, {alias}attempts, " +
        $"{alias}created_at, {alias}updated_at, {alias}node, {alias}next_attempt_at, {alias}last_error, {alias}is_capped, " +
        $"{alias}digest_deliveries, {alias}digest_subject_count, {alias}digest_subjects";

    private static NotificationLease ReadLease(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), ReadTime(reader, 2));

    private static NotificationDelivery ReadDelivery(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Rule = reader.GetString(1),
        Subject = reader.GetString(2),
        State = (NotificationDeliveryState)reader.GetInt32(3),
        IsTest = reader.GetBoolean(4),
        IsDigest = reader.GetBoolean(5),
        Attempts = reader.GetInt32(6),
        CreatedAt = ReadTime(reader, 7),
        UpdatedAt = ReadTime(reader, 8),
        Node = reader.GetString(9),
        NextAttemptAt = ReadTime(reader, 10),
        LastError = ReadText(reader, 11),
        IsCapped = reader.GetBoolean(12),
        Digest = reader.GetBoolean(5) && !reader.IsDBNull(13)
            ? new NotificationDigest
            {
                SuppressedDeliveries = reader.GetInt32(13),
                SuppressedSubjects = reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                Subjects = reader.IsDBNull(15) ? [] : SqliteJson.ReadRequiredStrings(reader.GetString(15)),
            }
            : null,
    };

    /// <summary>The node that holds the lease under the token, unexpired at the write's time; null when none does.</summary>
    private async Task<string?> HolderAsync(SqliteJobStore.Scope scope, string leaseToken, CancellationToken ct)
    {
        await using var command = scope.Command(_heldLease);
        Add(command.Parameters, "token", SqliteType.Text, leaseToken);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>
    /// Creates the delivery of a rule's firing in the caller's write, which has checked the lease: Suppressed as a
    /// duplicate while the subject cooldown is open, else Suppressed by the cap while the open rule cooldown is full,
    /// else Pending, opening the cooldowns.
    /// </summary>
    private async Task<NotificationDelivery> DecideRuleDeliveryAsync(
        SqliteJobStore.Scope scope, string node, NotificationFiring firing, CancellationToken ct)
    {
        // The cooldowns' ends are the write's time plus the cooldown, added in SQL, where an overflow would become a real.
        if (firing.Cooldown > DateTimeOffset.MaxValue - scope.Now)
        {
            throw new ArgumentOutOfRangeException(nameof(firing), firing.Cooldown, "The store's time plus the cooldown is not a representable time.");
        }

        bool duplicate;
        long? ruleCooldown;
        long createdPending;
        await using (var command = scope.Command(_readCooldowns))
        {
            Add(command.Parameters, "rule", SqliteType.Text, firing.Rule);
            Add(command.Parameters, "subject", SqliteType.Text, firing.Subject);
            (duplicate, ruleCooldown, createdPending) = await ReadSingleAsync(
                command,
                static r => (r.GetBoolean(0), r.IsDBNull(1) ? (long?)null : r.GetInt64(1), r.IsDBNull(2) ? 0L : r.GetInt64(2)),
                ct).ConfigureAwait(false);
        }

        var capped = !duplicate && ruleCooldown is not null && createdPending >= firing.MaxDeliveriesPerCooldown;
        var opens = !duplicate && !capped;
        if (opens && ruleCooldown is { } open)
        {
            await using var command = scope.Command(_countInRuleCooldown);
            Add(command.Parameters, "id", SqliteType.Integer, open);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else if (opens)
        {
            await using var command = scope.Command(_openRuleCooldown);
            Add(command.Parameters, "rule", SqliteType.Text, firing.Rule);
            AddDuration(command.Parameters, "cooldown_ticks", firing.Cooldown);
            ruleCooldown = await ReadSingleAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        }

        await using (var command = scope.Command(_createRuleDelivery))
        {
            var p = command.Parameters;
            Add(p, "rule", SqliteType.Text, firing.Rule);
            Add(p, "subject", SqliteType.Text, firing.Subject);
            Add(p, "state", SqliteType.Integer, (long)(opens ? NotificationDeliveryState.Pending : NotificationDeliveryState.Suppressed));
            Add(p, "node", SqliteType.Text, node);
            AddDuration(p, "cooldown_ticks", opens ? firing.Cooldown : null);
            Add(p, "rule_cooldown", SqliteType.Integer, duplicate ? null : ruleCooldown);
            AddFlag(p, "is_capped", capped);
            return await ReadSingleAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }
    }
}
