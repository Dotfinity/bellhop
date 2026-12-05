using System.Data;
using Bellhop.Notifications;
using Bellhop.PostgreSql.Schema;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Storage;

/// <summary>
/// The PostgreSQL store's notification lease, published rules and deliveries, in the tables migration 5 adds, the
/// delivery columns of migration 11, the cooldowns of migration 14 and the rule versions and event marks of migration
/// 16. Every decision about time is made by the database's clock, <c>now()</c>.
/// </summary>
/// <remarks>
/// <para>
/// The lease is one row. A take inserts it, or replaces it only while it has expired, in one statement, so of two takes
/// racing for a free lease the second waits on the row and then finds it held. Every write under the lease first locks
/// the row FOR SHARE where it is held under the writer's token and unexpired, in the same statement or transaction as
/// the write: a take, renewal or release waits for that write to commit, and a write that waited for one of them reads
/// the row again and finds the lease gone. So a write lands only while its token holds the lease.
/// </para>
/// <para>
/// A rule's firing, a rule's evaluation and a digest pass lock the row FOR UPDATE instead, which conflicts with FOR
/// SHARE too: they take turns with each other and with every other write under the lease, the sender's included, so the
/// cooldowns, versions and marks they read cannot change before they commit, and two firings at once never both see
/// room under a cap.
/// </para>
/// <para>
/// Every transaction this store opens is begun READ COMMITTED whatever the database's default, since each statement
/// after the lock must take a new snapshot to see what committed while it waited.
/// </para>
/// </remarks>
internal sealed class PostgreSqlAlertsStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _takeLease;
    private readonly string _renewLease;
    private readonly string _releaseLease;
    private readonly string _getLease;
    private readonly string _lockLease;
    private readonly string _lockLeaseForDecision;
    private readonly string _readCooldowns;
    private readonly string _openRuleCooldown;
    private readonly string _countInRuleCooldown;
    private readonly string _createRuleDelivery;
    private readonly string _createDigests;
    private readonly PostgreSqlRuleEvaluator _evaluator;
    private readonly string _upsertRuleSet;
    private readonly string _deleteRules;
    private readonly string _insertRules;
    private readonly string _getRules;
    private readonly string _createDelivery;
    private readonly string _updateDelivery;
    private readonly string _getDeliveries;
    private readonly string _getDueDeliveries;
    private readonly string _getLatestDeliveries;
    private readonly string _getLatestDeliveriesInState;
    private readonly string _lockRuleSet;
    private readonly string _requestTest;

    public PostgreSqlAlertsStore(NpgsqlDataSource dataSource, string schema, ILogger logger)
    {
        _dataSource = dataSource;
        var s = SchemaName.Quote(schema);
        var held = $"SELECT node FROM {s}.notification_lease WHERE id = 1 AND token = @token AND expires_at >= now() FOR SHARE";
        const string DeliveryColumns =
            "d.id, d.rule, d.subject, d.state, d.is_test, d.is_digest, d.attempts, d.created_at, d.updated_at, d.node, d.next_attempt_at, d.last_error, " +
            "d.is_capped, d.digest_deliveries, d.digest_subject_count, d.digest_subjects";
        var pending = (int)NotificationDeliveryState.Pending;

        _takeLease = $"""
            INSERT INTO {s}.notification_lease AS l (id, token, node, expires_at)
            VALUES (1, lpad(nextval('{s}.lease_tokens')::text, 19, '0'), @node, now() + @lease)
            ON CONFLICT (id) DO UPDATE SET token = excluded.token, node = excluded.node, expires_at = excluded.expires_at
            WHERE l.expires_at < now()
            RETURNING token, node, expires_at
            """;

        _renewLease = $"""
            UPDATE {s}.notification_lease
            SET expires_at = greatest(expires_at, now() + @lease)
            WHERE id = 1 AND token = @token AND expires_at >= now()
            RETURNING expires_at
            """;

        _releaseLease = $"DELETE FROM {s}.notification_lease WHERE id = 1 AND token = @token";

        _getLease = $"SELECT token, node, expires_at FROM {s}.notification_lease WHERE id = 1 AND expires_at >= now()";

        _lockLease = held;

        _lockLeaseForDecision = $"SELECT node FROM {s}.notification_lease WHERE id = 1 AND token = @token AND expires_at >= now() FOR UPDATE";

        // Always one row.
        _readCooldowns = $"""
            WITH open_rule_cooldown AS ({OpenRuleCooldown(s, "@rule")})
            SELECT {SubjectCooldownOpen(s, "@rule", "@subject")}, c.id, c.created_pending
            FROM (SELECT) AS one
            LEFT JOIN open_rule_cooldown AS c ON true
            """;

        // Durations are whole microseconds times a microsecond, for the reason _updateDelivery's comment gives.
        _openRuleCooldown = $"""
            INSERT INTO {s}.notification_rule_cooldowns (rule, opened_at, ends_at, created_pending)
            VALUES (@rule, now(), now() + @cooldown_us * interval '1 microsecond', 1)
            RETURNING id
            """;

        _countInRuleCooldown = $"UPDATE {s}.notification_rule_cooldowns SET created_pending = created_pending + 1 WHERE id = @id";

        // A null @cooldown_us, for a suppressed delivery, leaves cooldown_ends_at null: it opens no subject cooldown.
        _createRuleDelivery = $"""
            INSERT INTO {s}.notification_deliveries AS d (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node,
                next_attempt_at, cooldown_ends_at, rule_cooldown, is_capped)
            VALUES (@rule, @subject, @state, false, false, 0, now(), now(), @node, now(), now() + @cooldown_us * interval '1 microsecond',
                @rule_cooldown, @is_capped)
            RETURNING {DeliveryColumns}
            """;

        // One statement: the ended rule cooldowns are deleted, and each one's capped deliveries are read from the
        // statement's snapshot, so a rule cooldown is digested once. Identity values are drawn after the ORDER BY, so the
        // digests' ids follow their rule cooldowns' order.
        _createDigests = $"""
            WITH ended AS (
                DELETE FROM {s}.notification_rule_cooldowns AS c
                WHERE c.ends_at <= now()
                    AND NOT EXISTS (SELECT FROM {s}.notification_deliveries AS p WHERE p.state = {pending} AND p.rule_cooldown = c.id)
                RETURNING c.id, c.rule
            ),
            subjects AS (
                SELECT x.rule_cooldown, x.subject, count(*) AS deliveries, min(x.id) AS first_id
                FROM {s}.notification_deliveries AS x
                WHERE x.is_capped AND x.rule_cooldown = ANY (ARRAY(SELECT e.id FROM ended AS e))
                GROUP BY x.rule_cooldown, x.subject
            ),
            digests AS (
                SELECT g.rule_cooldown, sum(g.deliveries)::integer AS deliveries, count(*)::integer AS subject_count,
                    (array_agg(g.subject ORDER BY g.first_id))[1 : {NotificationDigest.MaxSubjects}] AS subjects
                FROM subjects AS g
                GROUP BY g.rule_cooldown
            )
            INSERT INTO {s}.notification_deliveries AS d (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node,
                next_attempt_at, digest_deliveries, digest_subject_count, digest_subjects)
            SELECT e.rule, @subject, {pending}, false, true, 0, now(), now(), @node, now(), g.deliveries, g.subject_count, g.subjects
            FROM digests AS g
            JOIN ended AS e ON e.id = g.rule_cooldown
            ORDER BY e.id
            RETURNING {DeliveryColumns}
            """;

        _upsertRuleSet = $"""
            INSERT INTO {s}.notification_rule_set (id, node, published_at) VALUES (1, @node, now())
            ON CONFLICT (id) DO UPDATE SET node = excluded.node, published_at = excluded.published_at
            """;

        _deleteRules = $"DELETE FROM {s}.notification_rules";

        _insertRules = $"""
            INSERT INTO {s}.notification_rules (name, trigger, channel, threshold, window_ticks, tolerance_ticks, template,
                cooldown_ticks, origin, overrides_configuration)
            SELECT * FROM unnest(@names, @triggers, @channels, @thresholds, @windows, @tolerances, @templates, @cooldowns,
                @origins, @overrides)
            """;

        // One statement, so the publisher and the rules are read from one snapshot.
        _getRules = $"""
            SELECT s.node, s.published_at, r.name, r.trigger, r.channel, r.threshold, r.window_ticks, r.tolerance_ticks,
                r.template, r.cooldown_ticks, r.origin, r.overrides_configuration
            FROM {s}.notification_rule_set AS s
            LEFT JOIN {s}.notification_rules AS r ON true
            WHERE s.id = 1
            """;

        _createDelivery = $"""
            WITH lease AS ({held})
            INSERT INTO {s}.notification_deliveries AS d (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node,
                next_attempt_at)
            SELECT @rule, @subject, @state, @is_test, @is_digest, 0, now(), now(), lease.node, now() FROM lease
            RETURNING {DeliveryColumns}
            """;

        // The delay is whole microseconds times a microsecond, an interval of time only: an interval of days would be
        // added in the session's time zone, which makes a day across a daylight saving change 23 or 25 hours.
        _updateDelivery = $"""
            WITH lease AS ({held})
            UPDATE {s}.notification_deliveries AS d
            SET state = @state, attempts = @attempts, updated_at = now(), node = lease.node,
                next_attempt_at = CASE WHEN @state = {pending} THEN now() + @retry_after_us * interval '1 microsecond' ELSE d.next_attempt_at END,
                last_error = coalesce(@last_error, d.last_error)
            FROM lease
            WHERE d.id = @id AND d.state = {pending}
            RETURNING {DeliveryColumns}
            """;

        _getDeliveries = $"""
            SELECT {DeliveryColumns}
            FROM {s}.notification_deliveries AS d
            WHERE d.id > @after
            ORDER BY d.id
            LIMIT @max_count
            """;

        // The state is written out, not a parameter, so the planner matches the partial index of the pending deliveries,
        // which gives this order without a sort.
        _getDueDeliveries = $"""
            SELECT {DeliveryColumns}
            FROM {s}.notification_deliveries AS d
            WHERE d.state = {pending} AND d.next_attempt_at <= now()
            ORDER BY d.next_attempt_at, d.id
            LIMIT @max_count
            """;

        _getLatestDeliveries = $"""
            SELECT {DeliveryColumns}
            FROM {s}.notification_deliveries AS d
            ORDER BY d.id DESC
            LIMIT @max_count
            """;

        _getLatestDeliveriesInState = $"""
            SELECT {DeliveryColumns}
            FROM {s}.notification_deliveries AS d
            WHERE d.state = @state
            ORDER BY d.id DESC
            LIMIT @max_count
            """;

        _lockRuleSet = $"SELECT 1 FROM {s}.notification_rule_set WHERE id = 1 FOR UPDATE";

        // existing is read once (MATERIALIZED) and is empty unless the rule is published, so a pending test delivery of a
        // rule no longer published is not returned. The insert's snapshot is the statement's, so the outer query never
        // sees the row it inserts: exactly one of the two branches has a row.
        _requestTest = $"""
            WITH published AS (
                SELECT r.name FROM {s}.notification_rules AS r WHERE r.name = @rule
            ),
            existing AS MATERIALIZED (
                SELECT {DeliveryColumns}
                FROM {s}.notification_deliveries AS d
                WHERE d.state = {pending} AND d.is_test AND d.rule = @rule AND EXISTS (SELECT FROM published)
                ORDER BY d.id
                LIMIT 1
            ),
            created AS (
                INSERT INTO {s}.notification_deliveries AS d (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at,
                    node, next_attempt_at)
                SELECT published.name, @subject, {pending}, true, false, 0, now(), now(), @node, now()
                FROM published
                WHERE NOT EXISTS (SELECT FROM existing)
                RETURNING {DeliveryColumns}
            )
            SELECT * FROM existing
            UNION ALL
            SELECT * FROM created
            """;

        _evaluator = new PostgreSqlRuleEvaluator(schema, DecideRuleDeliveryAsync, logger);
    }

    /// <summary>
    /// Whether the subject cooldown of a rule and subject, both SQL expressions, is open: only the latest delivery that
    /// opened one can be, as a firing opens one only when none is open, and it is open while that delivery is pending, or
    /// sent and its end is later than now().
    /// </summary>
    public static string SubjectCooldownOpen(string s, string rule, string subject) => $"""
        EXISTS (
            SELECT FROM (
                SELECT o.state, o.cooldown_ends_at
                FROM {s}.notification_deliveries AS o
                WHERE o.rule = {rule} AND o.subject = {subject} AND o.cooldown_ends_at IS NOT NULL
                ORDER BY o.id DESC
                LIMIT 1
            ) AS opener
            WHERE opener.state = {(int)NotificationDeliveryState.Pending}
                OR (opener.state = {(int)NotificationDeliveryState.Sent} AND opener.cooldown_ends_at > now()))
        """;

    /// <summary>
    /// The rule's open rule cooldown, its id and created_pending, as at most one row: only a rule's latest rule cooldown can
    /// be open, while its end is later than now() or a delivery created Pending in it is still pending.
    /// </summary>
    public static string OpenRuleCooldown(string s, string rule) => $"""
        SELECT c.id, c.created_pending
        FROM (
            SELECT r.id, r.ends_at, r.created_pending
            FROM {s}.notification_rule_cooldowns AS r
            WHERE r.rule = {rule}
            ORDER BY r.id DESC
            LIMIT 1
        ) AS c
        WHERE c.ends_at > now()
            OR EXISTS (SELECT FROM {s}.notification_deliveries AS p WHERE p.state = {(int)NotificationDeliveryState.Pending} AND p.rule_cooldown = c.id)
        """;

    public async Task<NotificationLease?> TakeLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_takeLease);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        Add(command.Parameters, "lease", NpgsqlDbType.Interval, leaseDuration);
        return await ReadOptionalAsync(command, ReadLease, ct).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> RenewLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_renewLease);
        Add(command.Parameters, "token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "lease", NpgsqlDbType.Interval, leaseDuration);
        return await ReadOptionalAsync(command, static reader => (DateTimeOffset?)reader.GetFieldValue<DateTimeOffset>(0), ct)
            .ConfigureAwait(false);
    }

    public async Task<bool> ReleaseLeaseAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_releaseLease);
        Add(command.Parameters, "token", NpgsqlDbType.Text, leaseToken);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<NotificationLease?> GetLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand(_getLease);
        return await ReadOptionalAsync(command, ReadLease, ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction: the lease row is locked first, so no take can land until the rules are replaced, and none of
    /// the rules is written when the lease is not held.
    /// </remarks>
    public async Task<bool> PublishRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        PublishedNotificationRule.ValidateAll(rules, nameof(rules));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        string? node;
        await using (var command = new NpgsqlCommand(_lockLease, connection, transaction))
        {
            Add(command.Parameters, "token", NpgsqlDbType.Text, leaseToken);
            node = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }

        if (node is null)
        {
            return false;
        }

        await using (var command = new NpgsqlCommand(_upsertRuleSet, connection, transaction))
        {
            Add(command.Parameters, "node", NpgsqlDbType.Text, node);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var command = new NpgsqlCommand(_deleteRules, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (rules.Count > 0)
        {
            await using var command = new NpgsqlCommand(_insertRules, connection, transaction);
            var p = command.Parameters;
            Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, rules.Select(r => r.Rule.Name).ToArray());
            Add(p, "triggers", NpgsqlDbType.Array | NpgsqlDbType.Integer, rules.Select(r => (int)r.Rule.Trigger).ToArray());
            Add(p, "channels", NpgsqlDbType.Array | NpgsqlDbType.Text, rules.Select(r => r.Rule.Channel).ToArray());
            Add(p, "thresholds", NpgsqlDbType.Array | NpgsqlDbType.Double, rules.Select(r => r.Rule.Threshold).ToArray());
            Add(p, "windows", NpgsqlDbType.Array | NpgsqlDbType.Bigint, rules.Select(r => r.Rule.Window?.Ticks).ToArray());
            Add(p, "tolerances", NpgsqlDbType.Array | NpgsqlDbType.Bigint, rules.Select(r => r.Rule.Tolerance?.Ticks).ToArray());
            Add(p, "templates", NpgsqlDbType.Array | NpgsqlDbType.Text, rules.Select(r => r.Rule.Template).ToArray());
            Add(p, "cooldowns", NpgsqlDbType.Array | NpgsqlDbType.Bigint, rules.Select(r => r.Rule.Cooldown.Ticks).ToArray());
            Add(p, "origins", NpgsqlDbType.Array | NpgsqlDbType.Integer, rules.Select(r => (int)r.Origin).ToArray());
            Add(p, "overrides", NpgsqlDbType.Array | NpgsqlDbType.Boolean, rules.Select(r => r.OverridesConfiguration).ToArray());
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<NotificationRuleSet?> GetRulesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand(_getRules);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        (string Node, DateTimeOffset PublishedAt)? publisher = null;
        var rules = new List<PublishedNotificationRule>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            publisher ??= (reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1));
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
                Template = reader.IsDBNull(8) ? null : reader.GetString(8),
                Cooldown = TimeSpan.FromTicks(reader.GetInt64(9)),
            };
            rules.Add(new PublishedNotificationRule(rule, (NotificationRuleOrigin)reader.GetInt32(10), reader.GetBoolean(11)));
        }

        // Sorted here, not by the "C" collation, whose UTF-8 byte order differs from ordinal order for some characters.
        return publisher is { } found
            ? new NotificationRuleSet(found.Node, found.PublishedAt, [.. rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal)])
            : null;
    }

    public async Task<NotificationDelivery?> CreateDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct)
    {
        NewNotificationDelivery.Validate(delivery, nameof(delivery));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_createDelivery);
        var p = command.Parameters;
        Add(p, "token", NpgsqlDbType.Text, leaseToken);
        Add(p, "rule", NpgsqlDbType.Text, delivery.Rule);
        Add(p, "subject", NpgsqlDbType.Text, delivery.Subject);
        Add(p, "state", NpgsqlDbType.Integer, (int)delivery.State);
        Add(p, "is_test", NpgsqlDbType.Boolean, delivery.IsTest);
        Add(p, "is_digest", NpgsqlDbType.Boolean, delivery.IsDigest);
        return await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction. Its first statement locks the lease row FOR UPDATE where it is held under the token; with no row,
    /// nothing is written. The statements after it run on snapshots taken once the lock was granted, so they see every
    /// firing, digest pass and send outcome committed before, and none of those can commit until this one does.
    /// </remarks>
    public async Task<NotificationDelivery?> CreateRuleDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct)
    {
        NotificationFiring.Validate(firing, nameof(firing));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        if (await LockLeaseForDecisionAsync(connection, transaction, leaseToken, ct).ConfigureAwait(false) is not { } node)
        {
            return null;
        }

        var created = await DecideRuleDeliveryAsync(connection, transaction, node, firing, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return created;
    }

    /// <remarks>
    /// One transaction: the lease row is locked FOR UPDATE first, as for a firing, and the evaluation's reads and writes
    /// run after it, so they see every firing, evaluation and send outcome committed before.
    /// </remarks>
    public async Task<NotificationEvaluationResult?> EvaluateRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct)
    {
        NotificationEvaluation.Validate(evaluation, nameof(evaluation));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        if (await LockLeaseForDecisionAsync(connection, transaction, leaseToken, ct).ConfigureAwait(false) is not { } node)
        {
            return null;
        }

        var result = await _evaluator.EvaluateAsync(connection, transaction, node, evaluation, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Creates the delivery of a rule's firing in the caller's transaction, which has locked the lease row FOR UPDATE:
    /// Suppressed as a duplicate while the subject cooldown is open, else Suppressed by the cap while the open rule
    /// cooldown is full, else Pending, opening the cooldowns.
    /// </summary>
    private async Task<NotificationDelivery> DecideRuleDeliveryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string node, NotificationFiring firing, CancellationToken ct)
    {
        bool duplicate;
        long? ruleCooldown;
        int createdPending;
        await using (var command = new NpgsqlCommand(_readCooldowns, connection, transaction))
        {
            Add(command.Parameters, "rule", NpgsqlDbType.Text, firing.Rule);
            Add(command.Parameters, "subject", NpgsqlDbType.Text, firing.Subject);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            duplicate = reader.GetBoolean(0);
            ruleCooldown = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            createdPending = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
        }

        var capped = !duplicate && ruleCooldown is not null && createdPending >= firing.MaxDeliveriesPerCooldown;
        var opens = !duplicate && !capped;
        var cooldownMicroseconds = firing.Cooldown.Ticks / TimeSpan.TicksPerMicrosecond;
        if (opens && ruleCooldown is { } open)
        {
            await using var command = new NpgsqlCommand(_countInRuleCooldown, connection, transaction);
            Add(command.Parameters, "id", NpgsqlDbType.Bigint, open);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else if (opens)
        {
            await using var command = new NpgsqlCommand(_openRuleCooldown, connection, transaction);
            Add(command.Parameters, "rule", NpgsqlDbType.Text, firing.Rule);
            Add(command.Parameters, "cooldown_us", NpgsqlDbType.Bigint, cooldownMicroseconds);
            ruleCooldown = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as long?;
        }

        NotificationDelivery? created;
        await using (var command = new NpgsqlCommand(_createRuleDelivery, connection, transaction))
        {
            var p = command.Parameters;
            Add(p, "rule", NpgsqlDbType.Text, firing.Rule);
            Add(p, "subject", NpgsqlDbType.Text, firing.Subject);
            Add(p, "state", NpgsqlDbType.Integer, (int)(opens ? NotificationDeliveryState.Pending : NotificationDeliveryState.Suppressed));
            Add(p, "node", NpgsqlDbType.Text, node);
            Add(p, "cooldown_us", NpgsqlDbType.Bigint, opens ? cooldownMicroseconds : null);
            Add(p, "rule_cooldown", NpgsqlDbType.Bigint, duplicate ? null : ruleCooldown);
            Add(p, "is_capped", NpgsqlDbType.Boolean, capped);
            created = await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }

        return created ?? throw new InvalidOperationException("The insert of a rule's delivery returned no row.");
    }

    /// <remarks>
    /// One transaction: the lease row is locked FOR UPDATE first, as for a firing, and then one statement ends the rule
    /// cooldowns and inserts their digests.
    /// </remarks>
    public async Task<IReadOnlyList<NotificationDelivery>?> CreateDigestsAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        if (await LockLeaseForDecisionAsync(connection, transaction, leaseToken, ct).ConfigureAwait(false) is not { } node)
        {
            return null;
        }

        IReadOnlyList<NotificationDelivery> digests;
        await using (var command = new NpgsqlCommand(_createDigests, connection, transaction))
        {
            Add(command.Parameters, "subject", NpgsqlDbType.Text, NotificationDelivery.DigestSubject);
            Add(command.Parameters, "node", NpgsqlDbType.Text, node);
            digests = await ReadDeliveriesAsync(command, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        // RETURNING promises no order; the ids follow the rule cooldowns'.
        return [.. digests.OrderBy(d => d.Id)];
    }

    public async Task<NotificationDelivery?> UpdateDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        NotificationDeliveryUpdate.Validate(update, nameof(update));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_updateDelivery);
        var p = command.Parameters;
        Add(p, "token", NpgsqlDbType.Text, leaseToken);
        Add(p, "id", NpgsqlDbType.Bigint, update.Id);
        Add(p, "state", NpgsqlDbType.Integer, (int)update.State);
        Add(p, "attempts", NpgsqlDbType.Integer, update.Attempts);
        Add(p, "retry_after_us", NpgsqlDbType.Bigint, update.RetryAfter.Ticks / TimeSpan.TicksPerMicrosecond);
        Add(p, "last_error", NpgsqlDbType.Text, update.LastError);
        return await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<NotificationDelivery>> GetDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_getDeliveries);
        Add(command.Parameters, "after", NpgsqlDbType.Bigint, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadDeliveriesAsync(command, ct).ConfigureAwait(false);
    }

    /// <remarks>One statement, on the partial index of the pending deliveries by due time and id.</remarks>
    public async Task<IReadOnlyList<NotificationDelivery>> GetDueDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_getDueDeliveries);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadDeliveriesAsync(command, ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction, needing no lease. Its first statement locks the published rule set's row FOR UPDATE, so
    /// requests, and publications, which update that row, take turns; with no row nothing is published and nothing is
    /// written. The next statement runs on a snapshot taken after the lock was granted, so it sees the test delivery an
    /// earlier request committed, and it inserts one only when the rule is published under exactly that name and none
    /// of its test deliveries is pending.
    /// </remarks>
    public async Task<NotificationDelivery?> RequestTestAsync(string rule, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        // No published rule holds a NUL or an unpaired surrogate, and PostgreSQL text cannot take them: no rule has this
        // name, as the in-memory store finds.
        if (StoreText.FindProblem(rule, int.MaxValue, allowBlank: true) is not null)
        {
            return null;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using (var command = new NpgsqlCommand(_lockRuleSet, connection, transaction))
        {
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            {
                return null;
            }
        }

        NotificationDelivery? delivery;
        await using (var command = new NpgsqlCommand(_requestTest, connection, transaction))
        {
            Add(command.Parameters, "rule", NpgsqlDbType.Text, rule);
            Add(command.Parameters, "subject", NpgsqlDbType.Text, NotificationDelivery.TestSubject);
            Add(command.Parameters, "node", NpgsqlDbType.Text, node);
            delivery = await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return delivery;
    }

    /// <remarks>One statement, newest first by the primary key, or by the index of the deliveries by state and id.</remarks>
    public async Task<IReadOnlyList<NotificationDelivery>> GetLatestDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(state is null ? _getLatestDeliveries : _getLatestDeliveriesInState);
        if (state is { } only)
        {
            Add(command.Parameters, "state", NpgsqlDbType.Integer, (int)only);
        }

        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadDeliveriesAsync(command, ct).ConfigureAwait(false);
    }

    private static NotificationLease ReadLease(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2));

    private static NotificationDelivery ReadDelivery(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Rule = reader.GetString(1),
        Subject = reader.GetString(2),
        State = (NotificationDeliveryState)reader.GetInt32(3),
        IsTest = reader.GetBoolean(4),
        IsDigest = reader.GetBoolean(5),
        Attempts = reader.GetInt32(6),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(7),
        UpdatedAt = reader.GetFieldValue<DateTimeOffset>(8),
        Node = reader.GetString(9),
        NextAttemptAt = reader.GetFieldValue<DateTimeOffset>(10),
        LastError = reader.IsDBNull(11) ? null : reader.GetString(11),
        IsCapped = reader.GetBoolean(12),
        Digest = reader.GetBoolean(5) && !reader.IsDBNull(13)
            ? new NotificationDigest
            {
                SuppressedDeliveries = reader.GetInt32(13),
                SuppressedSubjects = reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                Subjects = reader.IsDBNull(15) ? [] : reader.GetFieldValue<string[]>(15),
            }
            : null,
    };

    private async Task<string?> LockLeaseForDecisionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string leaseToken, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(_lockLeaseForDecision, connection, transaction);
        Add(command.Parameters, "token", NpgsqlDbType.Text, leaseToken);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static async Task<IReadOnlyList<NotificationDelivery>> ReadDeliveriesAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var deliveries = new List<NotificationDelivery>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            deliveries.Add(ReadDelivery(reader));
        }

        return deliveries;
    }

    private static async Task<T?> ReadOptionalAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? read(reader) : default;
    }

    private static void Add(NpgsqlParameterCollection parameters, string name, NpgsqlDbType type, object? value) =>
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
}
