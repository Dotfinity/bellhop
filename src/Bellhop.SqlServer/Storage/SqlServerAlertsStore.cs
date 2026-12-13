using System.Data;
using System.Globalization;
using System.Text;
using Bellhop.Notifications;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using static Bellhop.SqlServer.Storage.SqlServerJobStore;

namespace Bellhop.SqlServer.Storage;

/// <summary>
/// The SQL Server store's notification lease, published rules and deliveries, with their cooldowns, rule versions and
/// event marks. Every decision about time is made by the database's clock, <c>SYSUTCDATETIME()</c>, taken once per batch.
/// </summary>
/// <remarks>
/// <para>
/// The lease is one row. A take reads it with <c>UPDLOCK</c> and <c>HOLDLOCK</c>, so of two takes racing for a free lease
/// the second waits and then finds it held. Every write under the lease first reads the row with <c>HOLDLOCK</c>, a
/// shared lock kept to the end of its transaction, where it is held under the writer's token and unexpired: a take,
/// renewal or release waits for that write to commit, and a write that waited for one of them reads the row again and
/// finds the lease gone. So a write lands only while its token holds the lease. Those hints read the latest committed
/// row whether or not READ_COMMITTED_SNAPSHOT is on.
/// </para>
/// <para>
/// A rule's firing, a rule's evaluation and a digest pass take the row with <c>XLOCK</c> instead, which conflicts with
/// the shared lock too (an update lock would not): they take turns with each other and with every other write under the
/// lease, the sender's included, so the cooldowns, versions and marks they read cannot change before they commit, and
/// two firings at once never both see room under a cap.
/// </para>
/// <para>
/// A delivery's rule and subject are any text, so they are compared exactly, trailing spaces included (SQL Server
/// ignores them in an equality); a subject by its SHA-256, which the subject cooldowns' index keys, and by itself.
/// </para>
/// </remarks>
internal sealed class SqlServerAlertsStore
{
    // Rules are inserted this many to a statement: ten parameters each, well under the 2,100 a command takes.
    private const int _rulesPerInsert = 100;

    private readonly SqlServerJobStore _store;
    private readonly string _takeLease;
    private readonly string _renewLease;
    private readonly string _releaseLease;
    private readonly string _getLease;
    private readonly string _lockLease;
    private readonly string _lockLeaseForDecision;
    private readonly string _decideRuleDelivery;
    private readonly string _createDigests;
    private readonly SqlServerRuleEvaluator _evaluator;
    private readonly string _replaceRuleSet;
    private readonly string _insertRules;
    private readonly string _getRules;
    private readonly string _createDelivery;
    private readonly string _updateDelivery;
    private readonly string _getDeliveries;
    private readonly string _getDueDeliveries;
    private readonly string _getLatestDeliveries;
    private readonly string _getLatestDeliveriesInState;
    private readonly string _requestTest;

    public SqlServerAlertsStore(SqlServerJobStore store, string schema, ILogger logger)
    {
        _store = store;
        var s = SchemaName.Quote(schema);
        var pending = StoreSql.Number(NotificationDeliveryState.Pending);
        var suppressed = StoreSql.Number(NotificationDeliveryState.Suppressed);

        // Sets @lease_node to the holder where the lease is held under @token at @now, and keeps the row's shared lock to
        // the end of the transaction.
        var held = $"""
            SELECT @lease_node = l.node
            FROM {s}.notification_lease AS l WITH (HOLDLOCK, ROWLOCK)
            WHERE l.id = 1 AND {StoreSql.Exact("l.token", "@token")} AND l.expires_at >= @now;
            """;

        // A lease longer than the time left before datetime2's end runs to that end.
        var expires = $"""
            CASE WHEN @lease <= {StoreSql.MaxTicks} - {StoreSql.Ticks("@now")} THEN {StoreSql.FromTicks($"{StoreSql.Ticks("@now")} + @lease")}
                ELSE {StoreSql.FromTicks(StoreSql.MaxTicks.ToString(CultureInfo.InvariantCulture))} END
            """;

        _takeLease = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @found bit = 0, @held_until datetime2(7), @token_value bigint, @token nvarchar(64);
            SELECT @found = 1, @held_until = l.expires_at
            FROM {s}.notification_lease AS l WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
            WHERE l.id = 1;
            IF @found = 1 AND @held_until >= @now
                RETURN;

            SET @token_value = NEXT VALUE FOR {s}.lease_tokens;
            SET @token = {StoreSql.IdText("@token_value")};
            IF @found = 1
                UPDATE {s}.notification_lease
                SET token = @token, node = @node, expires_at = {expires}
                OUTPUT inserted.token, inserted.node, inserted.expires_at
                WHERE id = 1;
            ELSE
                INSERT INTO {s}.notification_lease (id, token, node, expires_at)
                OUTPUT inserted.token, inserted.node, inserted.expires_at
                VALUES (1, @token, @node, {expires});
            """;

        _renewLease = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            UPDATE {s}.notification_lease
            SET expires_at = CASE WHEN expires_at > {expires} THEN expires_at ELSE {expires} END
            OUTPUT inserted.expires_at
            WHERE id = 1 AND {StoreSql.Exact("token", "@token")} AND expires_at >= @now;
            """;

        _releaseLease = $"DELETE FROM {s}.notification_lease WHERE id = 1 AND {StoreSql.Exact("token", "@token")}";

        _getLease = $"SELECT token, node, expires_at FROM {s}.notification_lease WHERE id = 1 AND expires_at >= SYSUTCDATETIME()";

        _lockLease = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @lease_node nvarchar(200);
            {held}
            SELECT @lease_node;
            """;

        _lockLeaseForDecision = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            SELECT l.node
            FROM {s}.notification_lease AS l WITH (XLOCK, HOLDLOCK, ROWLOCK)
            WHERE l.id = 1 AND {StoreSql.Exact("l.token", "@token")} AND l.expires_at >= @now;
            """;

        // Suppressed as a duplicate while the subject cooldown is open, else Suppressed by the cap while the open rule
        // cooldown is full, else Pending, opening the cooldowns. A suppressed delivery opens no subject cooldown, and a
        // duplicate is in no rule cooldown. One row: the delivery.
        _decideRuleDelivery = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @duplicate bit = CASE WHEN {SubjectCooldownOpen(s, "@rule", "@subject")} THEN 1 ELSE 0 END;
            DECLARE @rule_cooldown bigint, @created_pending int = 0, @capped bit = 0, @opens bit = 0;
            SELECT @rule_cooldown = c.id, @created_pending = c.created_pending FROM ({OpenRuleCooldown(s, "@rule")}) AS c;
            SET @capped = CASE WHEN @duplicate = 0 AND @rule_cooldown IS NOT NULL AND @created_pending >= @cap THEN 1 ELSE 0 END;
            SET @opens = CASE WHEN @duplicate = 0 AND @capped = 0 THEN 1 ELSE 0 END;
            BEGIN TRY
                IF @opens = 1 AND @rule_cooldown IS NOT NULL
                    UPDATE {s}.notification_rule_cooldowns SET created_pending = created_pending + 1 WHERE id = @rule_cooldown;
                ELSE IF @opens = 1
                BEGIN
                    INSERT INTO {s}.notification_rule_cooldowns ([rule], opened_at, ends_at, created_pending)
                    VALUES (@rule, @now, {StoreSql.FromTicks($"{StoreSql.Ticks("@now")} + @cooldown")}, 1);
                    SET @rule_cooldown = SCOPE_IDENTITY();
                END

                INSERT INTO {s}.notification_deliveries ([rule], subject, state, is_test, is_digest, attempts, created_at, updated_at,
                    node, next_attempt_at, cooldown_ends_at, rule_cooldown, is_capped)
                OUTPUT {DeliveryColumns("inserted")}
                VALUES (@rule, @subject, CASE WHEN @opens = 1 THEN {pending} ELSE {suppressed} END, 0, 0, 0, @now, @now,
                    @node, @now, CASE WHEN @opens = 1 THEN {StoreSql.FromTicks($"{StoreSql.Ticks("@now")} + @cooldown")} END,
                    CASE WHEN @duplicate = 0 THEN @rule_cooldown END, @capped);
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // The ended rule cooldowns are deleted, and each one's capped deliveries are read in the same transaction, after the
        // lease's lock, so a rule cooldown is digested once. Identity values follow the ORDER BY of an INSERT ... SELECT, so
        // the digests' ids follow their rule cooldowns' order. digest_subjects is a JSON array of the first subjects.
        _createDigests = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @ended TABLE (id bigint NOT NULL PRIMARY KEY, [rule] nvarchar(500) COLLATE {StoreSql.Binary} NOT NULL);
            DECLARE @subjects TABLE (rule_cooldown bigint NOT NULL, subject nvarchar(500) COLLATE {StoreSql.Binary} NOT NULL,
                deliveries int NOT NULL, first_id bigint NOT NULL);
            BEGIN TRY
                DELETE c
                OUTPUT deleted.id, deleted.[rule] INTO @ended (id, [rule])
                FROM {s}.notification_rule_cooldowns AS c
                WHERE c.ends_at <= @now
                    AND NOT EXISTS (SELECT 1 FROM {s}.notification_deliveries AS p WHERE p.state = {pending} AND p.rule_cooldown = c.id);

                INSERT INTO @subjects (rule_cooldown, subject, deliveries, first_id)
                SELECT x.rule_cooldown, x.subject, COUNT(*), MIN(x.id)
                FROM {s}.notification_deliveries AS x
                WHERE x.is_capped = 1 AND x.rule_cooldown IN (SELECT e.id FROM @ended AS e)
                GROUP BY x.rule_cooldown, x.subject_hash, x.subject;

                INSERT INTO {s}.notification_deliveries ([rule], subject, state, is_test, is_digest, attempts, created_at, updated_at,
                    node, next_attempt_at, digest_deliveries, digest_subject_count, digest_subjects)
                OUTPUT {DeliveryColumns("inserted")}
                SELECT e.[rule], @subject, {pending}, 0, 1, 0, @now, @now, @node, @now, g.deliveries, g.subject_count,
                    (SELECT N'[' + STRING_AGG(CAST(N'"' + STRING_ESCAPE(f.subject, 'json') + N'"' AS nvarchar(max)), N',')
                            WITHIN GROUP (ORDER BY f.first_id) + N']'
                        FROM (
                            SELECT TOP ({NotificationDigest.MaxSubjects}) z.subject, z.first_id
                            FROM @subjects AS z
                            WHERE z.rule_cooldown = e.id
                            ORDER BY z.first_id
                        ) AS f)
                FROM @ended AS e
                JOIN (
                    SELECT rule_cooldown, SUM(deliveries) AS deliveries, COUNT(*) AS subject_count FROM @subjects GROUP BY rule_cooldown
                ) AS g ON g.rule_cooldown = e.id
                ORDER BY e.id;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // Run after the lease's shared lock in the same transaction; the rules follow in _insertRules.
        _replaceRuleSet = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            BEGIN TRY
                UPDATE {s}.notification_rule_set WITH (HOLDLOCK) SET node = @node, published_at = @now WHERE id = 1;
                IF @@ROWCOUNT = 0
                    INSERT INTO {s}.notification_rule_set (id, node, published_at) VALUES (1, @node, @now);
                DELETE FROM {s}.notification_rules;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        _insertRules = $"""
            INSERT INTO {s}.notification_rules (name, [trigger], channel, threshold, window_ticks, tolerance_ticks, template,
                cooldown_ticks, origin, overrides_configuration)
            VALUES
            """;

        // One statement, so the publisher and the rules are read together.
        _getRules = $"""
            SELECT s.node, s.published_at, r.name, r.[trigger], r.channel, r.threshold, r.window_ticks, r.tolerance_ticks,
                r.template, r.cooldown_ticks, r.origin, r.overrides_configuration
            FROM {s}.notification_rule_set AS s
            LEFT JOIN {s}.notification_rules AS r ON 1 = 1
            WHERE s.id = 1
            """;

        _createDelivery = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @lease_node nvarchar(200);
            {held}
            IF @lease_node IS NOT NULL
                INSERT INTO {s}.notification_deliveries ([rule], subject, state, is_test, is_digest, attempts, created_at, updated_at,
                    node, next_attempt_at)
                OUTPUT {DeliveryColumns("inserted")}
                VALUES (@rule, @subject, @state, @is_test, @is_digest, 0, @now, @now, @lease_node, @now);
            """;

        _updateDelivery = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @lease_node nvarchar(200);
            {held}
            IF @lease_node IS NOT NULL
                UPDATE d
                SET state = @state, attempts = @attempts, updated_at = @now, node = @lease_node,
                    next_attempt_at = CASE WHEN @state = {pending} THEN {StoreSql.FromTicks($"{StoreSql.Ticks("@now")} + @retry_after")} ELSE d.next_attempt_at END,
                    last_error = COALESCE(@last_error, d.last_error)
                OUTPUT {DeliveryColumns("inserted")}
                FROM {s}.notification_deliveries AS d
                WHERE d.id = @id AND d.state = {pending};
            """;

        _getDeliveries = $"""
            SELECT TOP (@max_count) {DeliveryColumns("d")}
            FROM {s}.notification_deliveries AS d
            WHERE d.id > @after
            ORDER BY d.id
            """;

        // The state is written out, not a parameter, so the filtered index of the pending deliveries serves the read in
        // this order without a sort.
        _getDueDeliveries = $"""
            SELECT TOP (@max_count) {DeliveryColumns("d")}
            FROM {s}.notification_deliveries AS d
            WHERE d.state = {pending} AND d.next_attempt_at <= SYSUTCDATETIME()
            ORDER BY d.next_attempt_at, d.id
            """;

        _getLatestDeliveries = $"""
            SELECT TOP (@max_count) {DeliveryColumns("d")}
            FROM {s}.notification_deliveries AS d
            ORDER BY d.id DESC
            """;

        // By notification_deliveries_by_state, a FORCESEEK: the optimizer walks the primary key from the newest instead,
        // past every delivery in another state, which for a rare state is nearly all of them.
        _getLatestDeliveriesInState = $"""
            SELECT TOP (@max_count) {DeliveryColumns("d")}
            FROM {s}.notification_deliveries AS d WITH (FORCESEEK)
            WHERE d.state = @state
            ORDER BY d.id DESC
            """;

        // The published rule set's row is locked first, so requests, and publications, which update that row, take turns;
        // with no row nothing is published and nothing is returned. A pending test delivery is returned only while the rule
        // is published under exactly that name; else one is inserted for it.
        _requestTest = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @locked bit, @published nvarchar(200), @existing bigint;
            SELECT @locked = 1 FROM {s}.notification_rule_set WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE id = 1;
            IF @locked IS NULL
                RETURN;

            SELECT @published = r.name FROM {s}.notification_rules AS r WHERE {StoreSql.Exact("r.name", "@rule")};
            IF @published IS NULL
                RETURN;

            SELECT TOP (1) @existing = d.id
            FROM {s}.notification_deliveries AS d
            WHERE d.state = {pending} AND d.is_test = 1 AND {StoreSql.Exact("d.[rule]", "@published")}
            ORDER BY d.id;
            IF @existing IS NOT NULL
                SELECT {DeliveryColumns("d")} FROM {s}.notification_deliveries AS d WHERE d.id = @existing;
            ELSE
                INSERT INTO {s}.notification_deliveries ([rule], subject, state, is_test, is_digest, attempts, created_at, updated_at,
                    node, next_attempt_at)
                OUTPUT {DeliveryColumns("inserted")}
                VALUES (@published, @subject, {pending}, 1, 0, 0, @now, @now, @node, @now);
            """;

        _evaluator = new SqlServerRuleEvaluator(schema, DecideRuleDeliveryAsync, logger);
    }

    /// <summary>
    /// Whether the subject cooldown of a rule and subject, both SQL expressions, is open at <c>@now</c>: only the latest
    /// delivery that opened one can be, as a firing opens one only when none is open, and it is open while that delivery
    /// is pending, or sent and its end is later than now.
    /// </summary>
    public static string SubjectCooldownOpen(string s, string rule, string subject) => $"""
        EXISTS (
            SELECT 1 FROM (
                SELECT TOP (1) o.state, o.cooldown_ends_at
                FROM {s}.notification_deliveries AS o
                WHERE {StoreSql.Exact("o.[rule]", rule)} AND {SameSubject("o", subject)} AND o.cooldown_ends_at IS NOT NULL
                ORDER BY o.id DESC
            ) AS opener
            WHERE opener.state = {StoreSql.Number(NotificationDeliveryState.Pending)}
                OR (opener.state = {StoreSql.Number(NotificationDeliveryState.Sent)} AND opener.cooldown_ends_at > @now))
        """;

    /// <summary>
    /// The rule's open rule cooldown, its id and created_pending, as at most one row: only a rule's latest rule cooldown can
    /// be open, while its end is later than <c>@now</c> or a delivery created Pending in it is still pending.
    /// </summary>
    public static string OpenRuleCooldown(string s, string rule) => $"""
        SELECT c.id, c.created_pending
        FROM (
            SELECT TOP (1) r.id, r.ends_at, r.created_pending
            FROM {s}.notification_rule_cooldowns AS r
            WHERE {StoreSql.Exact("r.[rule]", rule)}
            ORDER BY r.id DESC
        ) AS c
        WHERE c.ends_at > @now
            OR EXISTS (SELECT 1 FROM {s}.notification_deliveries AS p WHERE p.state = {StoreSql.Number(NotificationDeliveryState.Pending)} AND p.rule_cooldown = c.id)
        """;

    /// <summary>
    /// Whether the subject of the delivery <paramref name="alias"/> is exactly <paramref name="subject"/>, by its hash,
    /// which the subject cooldowns' index keys and which differs for any other text, and by the text itself.
    /// </summary>
    public static string SameSubject(string alias, string subject) =>
        $"{alias}.subject_hash = CAST(HASHBYTES('SHA2_256', {subject}) AS binary(32)) AND {alias}.subject = {subject}";

    public async Task<NotificationLease?> TakeLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        return await _store.InTransactionAsync(
            "notification lease take",
            async (connection, transaction) =>
            {
                NotificationLease? lease;
                await using (var command = new SqlCommand(_takeLease, connection, transaction))
                {
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    Add(command.Parameters, "lease", SqlDbType.BigInt, leaseDuration.Ticks);
                    lease = await ReadOptionalAsync(command, ReadLease, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return lease;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> RenewLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        return await _store.OnConnectionAsync(
            "notification lease renewal",
            async connection =>
            {
                await using var command = new SqlCommand(_renewLease, connection);
                AddToken(command.Parameters, leaseToken);
                Add(command.Parameters, "lease", SqlDbType.BigInt, leaseDuration.Ticks);
                return await ReadOptionalAsync(command, static reader => (DateTimeOffset?)ReadTime(reader, 0), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<bool> ReleaseLeaseAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return await _store.OnConnectionAsync(
            "notification lease release",
            async connection =>
            {
                await using var command = new SqlCommand(_releaseLease, connection);
                AddToken(command.Parameters, leaseToken);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<NotificationLease?> GetLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await _store.OnConnectionAsync(
            "notification lease read",
            async connection =>
            {
                await using var command = new SqlCommand(_getLease, connection);
                return await ReadOptionalAsync(command, ReadLease, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction: the lease row's shared lock is taken first, so no take can land until the rules are replaced, and
    /// none of the rules is written when the lease is not held.
    /// </remarks>
    public async Task<bool> PublishRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        PublishedNotificationRule.ValidateAll(rules, nameof(rules));
        ct.ThrowIfCancellationRequested();

        return await _store.InTransactionAsync(
            "notification rules publication",
            async (connection, transaction) =>
            {
                string? node;
                await using (var command = new SqlCommand(_lockLease, connection, transaction))
                {
                    AddToken(command.Parameters, leaseToken);
                    node = await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) as string;
                }

                if (node is null)
                {
                    return false;
                }

                await using (var command = new SqlCommand(_replaceRuleSet, connection, transaction))
                {
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                foreach (var chunk in rules.Chunk(_rulesPerInsert))
                {
                    await using var command = new SqlCommand(InsertRules(chunk.Length), connection, transaction);
                    for (var i = 0; i < chunk.Length; i++)
                    {
                        var rule = chunk[i].Rule;
                        var p = command.Parameters;
                        Add(p, $"name{i}", SqlDbType.NVarChar, rule.Name, NotificationRule.MaxNameLength);
                        Add(p, $"trigger{i}", SqlDbType.Int, (int)rule.Trigger);
                        Add(p, $"channel{i}", SqlDbType.NVarChar, rule.Channel, NotificationRule.MaxNameLength);
                        Add(p, $"threshold{i}", SqlDbType.Float, rule.Threshold);
                        Add(p, $"window{i}", SqlDbType.BigInt, rule.Window?.Ticks);
                        Add(p, $"tolerance{i}", SqlDbType.BigInt, rule.Tolerance?.Ticks);
                        Add(p, $"template{i}", SqlDbType.NVarChar, rule.Template, -1);
                        Add(p, $"cooldown{i}", SqlDbType.BigInt, rule.Cooldown.Ticks);
                        Add(p, $"origin{i}", SqlDbType.Int, (int)chunk[i].Origin);
                        Add(p, $"overrides{i}", SqlDbType.Bit, chunk[i].OverridesConfiguration);
                    }

                    await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<NotificationRuleSet?> GetRulesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await _store.OnConnectionAsync<NotificationRuleSet?>(
            "notification rules read",
            async connection =>
            {
                await using var command = new SqlCommand(_getRules, connection);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                (string Node, DateTimeOffset PublishedAt)? publisher = null;
                var rules = new List<PublishedNotificationRule>();
                while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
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
                        Template = reader.IsDBNull(8) ? null : reader.GetString(8),
                        Cooldown = TimeSpan.FromTicks(reader.GetInt64(9)),
                    };
                    rules.Add(new PublishedNotificationRule(rule, (NotificationRuleOrigin)reader.GetInt32(10), reader.GetBoolean(11)));
                }

                return publisher is { } found
                    ? new NotificationRuleSet(found.Node, found.PublishedAt, [.. rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal)])
                    : null;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<NotificationDelivery?> CreateDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct)
    {
        NewNotificationDelivery.Validate(delivery, nameof(delivery));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return await _store.InTransactionAsync(
            "notification delivery create",
            async (connection, transaction) =>
            {
                NotificationDelivery? created;
                await using (var command = new SqlCommand(_createDelivery, connection, transaction))
                {
                    var p = command.Parameters;
                    AddToken(p, leaseToken);
                    Add(p, "rule", SqlDbType.NVarChar, delivery.Rule, NewNotificationDelivery.MaxTextLength);
                    Add(p, "subject", SqlDbType.NVarChar, delivery.Subject, NewNotificationDelivery.MaxTextLength);
                    Add(p, "state", SqlDbType.Int, (int)delivery.State);
                    Add(p, "is_test", SqlDbType.Bit, delivery.IsTest);
                    Add(p, "is_digest", SqlDbType.Bit, delivery.IsDigest);
                    created = await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return created;
            },
            ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction. It first takes the lease row with <c>XLOCK</c> where it is held under the token; with no row,
    /// nothing is written. The decision after it sees every firing, digest pass and send outcome committed before, and
    /// none of those can commit until this one does.
    /// </remarks>
    public async Task<NotificationDelivery?> CreateRuleDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct)
    {
        NotificationFiring.Validate(firing, nameof(firing));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return await _store.InTransactionAsync(
            "notification rule delivery",
            async (connection, transaction) =>
            {
                if (await LockLeaseForDecisionAsync(connection, transaction, leaseToken, ct).ConfigureAwait(false) is not { } node)
                {
                    return null;
                }

                var created = await DecideRuleDeliveryAsync(connection, transaction, node, firing, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return created;
            },
            ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction: the lease row is taken with <c>XLOCK</c> first, as for a firing, and the evaluation's reads and
    /// writes run after it, so they see every firing, evaluation and send outcome committed before.
    /// </remarks>
    public async Task<NotificationEvaluationResult?> EvaluateRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct)
    {
        NotificationEvaluation.Validate(evaluation, nameof(evaluation));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return await _store.InTransactionAsync(
            "notification rule evaluation",
            async (connection, transaction) =>
            {
                if (await LockLeaseForDecisionAsync(connection, transaction, leaseToken, ct).ConfigureAwait(false) is not { } node)
                {
                    return null;
                }

                var result = await _evaluator.EvaluateAsync(connection, transaction, node, evaluation, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return result;
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the delivery of a rule's firing in the caller's transaction, which has taken the lease row with
    /// <c>XLOCK</c>, in one batch.
    /// </summary>
    private async Task<NotificationDelivery> DecideRuleDeliveryAsync(
        SqlConnection connection, SqlTransaction transaction, string node, NotificationFiring firing, CancellationToken ct)
    {
        await using var command = new SqlCommand(_decideRuleDelivery, connection, transaction);
        var p = command.Parameters;
        Add(p, "rule", SqlDbType.NVarChar, firing.Rule, NewNotificationDelivery.MaxTextLength);
        Add(p, "subject", SqlDbType.NVarChar, firing.Subject, NewNotificationDelivery.MaxTextLength);
        Add(p, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
        Add(p, "cooldown", SqlDbType.BigInt, firing.Cooldown.Ticks);
        Add(p, "cap", SqlDbType.Int, firing.MaxDeliveriesPerCooldown);
        return await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The insert of a rule's delivery returned no row.");
    }

    /// <remarks>
    /// One transaction: the lease row is taken with <c>XLOCK</c> first, as for a firing, and then one batch ends the rule
    /// cooldowns and inserts their digests.
    /// </remarks>
    public async Task<IReadOnlyList<NotificationDelivery>?> CreateDigestsAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        var digests = await _store.InTransactionAsync<IReadOnlyList<NotificationDelivery>?>(
            "notification digests",
            async (connection, transaction) =>
            {
                if (await LockLeaseForDecisionAsync(connection, transaction, leaseToken, ct).ConfigureAwait(false) is not { } node)
                {
                    return null;
                }

                IReadOnlyList<NotificationDelivery> created;
                await using (var command = new SqlCommand(_createDigests, connection, transaction))
                {
                    Add(command.Parameters, "subject", SqlDbType.NVarChar, NotificationDelivery.DigestSubject, NewNotificationDelivery.MaxTextLength);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    created = await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return created;
            },
            ct).ConfigureAwait(false);

        // OUTPUT promises no order; the ids follow the rule cooldowns'.
        return digests is null ? null : [.. digests.OrderBy(d => d.Id)];
    }

    public async Task<NotificationDelivery?> UpdateDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        NotificationDeliveryUpdate.Validate(update, nameof(update));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return await _store.InTransactionAsync(
            "notification delivery update",
            async (connection, transaction) =>
            {
                NotificationDelivery? updated;
                await using (var command = new SqlCommand(_updateDelivery, connection, transaction))
                {
                    var p = command.Parameters;
                    AddToken(p, leaseToken);
                    Add(p, "id", SqlDbType.BigInt, update.Id);
                    Add(p, "state", SqlDbType.Int, (int)update.State);
                    Add(p, "attempts", SqlDbType.Int, update.Attempts);
                    Add(p, "retry_after", SqlDbType.BigInt, update.RetryAfter.Ticks);
                    Add(p, "last_error", SqlDbType.NVarChar, update.LastError, -1);
                    updated = await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return updated;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<NotificationDelivery>> GetDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await _store.OnConnectionAsync(
            "notification deliveries read",
            async connection =>
            {
                await using var command = new SqlCommand(_getDeliveries, connection);
                Add(command.Parameters, "after", SqlDbType.BigInt, after);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <remarks>One statement, on the filtered index of the pending deliveries by due time and id.</remarks>
    public async Task<IReadOnlyList<NotificationDelivery>> GetDueDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await _store.OnConnectionAsync(
            "due notification deliveries read",
            async connection =>
            {
                await using var command = new SqlCommand(_getDueDeliveries, connection);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// One transaction, needing no lease. Its first statement takes the published rule set's row with <c>UPDLOCK</c>, so
    /// requests, and publications, which update that row, take turns; with no row nothing is published and nothing is
    /// written. The statements after it see the test delivery an earlier request committed, and insert one only when the
    /// rule is published under exactly that name and none of its test deliveries is pending.
    /// </remarks>
    public async Task<NotificationDelivery?> RequestTestAsync(string rule, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        // No published rule's name is longer than a rule name can be, or holds a NUL or an unpaired surrogate: no rule
        // has this name, as the in-memory store finds. A longer one would be cut to the parameter's length.
        if (StoreText.FindProblem(rule, NotificationRule.MaxNameLength, allowBlank: true) is not null)
        {
            return null;
        }

        return await _store.InTransactionAsync(
            "notification test request",
            async (connection, transaction) =>
            {
                NotificationDelivery? delivery;
                await using (var command = new SqlCommand(_requestTest, connection, transaction))
                {
                    Add(command.Parameters, "rule", SqlDbType.NVarChar, rule, NotificationRule.MaxNameLength);
                    Add(command.Parameters, "subject", SqlDbType.NVarChar, NotificationDelivery.TestSubject, NewNotificationDelivery.MaxTextLength);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    delivery = await ReadOptionalAsync(command, ReadDelivery, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return delivery;
            },
            ct).ConfigureAwait(false);
    }

    /// <remarks>One statement, newest first by the primary key, or by the index of the deliveries by state and id.</remarks>
    public async Task<IReadOnlyList<NotificationDelivery>> GetLatestDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await _store.OnConnectionAsync(
            "latest notification deliveries read",
            async connection =>
            {
                await using var command = new SqlCommand(state is null ? _getLatestDeliveries : _getLatestDeliveriesInState, connection);
                if (state is { } only)
                {
                    Add(command.Parameters, "state", SqlDbType.Int, (int)only);
                }

                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadDelivery, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>The columns of a delivery in the order <see cref="ReadDelivery"/> reads them.</summary>
    private static string DeliveryColumns(string alias) =>
        $"{alias}.id, {alias}.[rule], {alias}.subject, {alias}.state, {alias}.is_test, {alias}.is_digest, {alias}.attempts, " +
        $"{alias}.created_at, {alias}.updated_at, {alias}.node, {alias}.next_attempt_at, {alias}.last_error, {alias}.is_capped, " +
        $"{alias}.digest_deliveries, {alias}.digest_subject_count, {alias}.digest_subjects";

    private string InsertRules(int count)
    {
        var sql = new StringBuilder(_insertRules);
        for (var i = 0; i < count; i++)
        {
            sql.Append(CultureInfo.InvariantCulture, $"{(i == 0 ? "    " : ",\n    ")}(@name{i}, @trigger{i}, @channel{i}, @threshold{i}, @window{i}, @tolerance{i}, @template{i}, @cooldown{i}, @origin{i}, @overrides{i})");
        }

        return sql.ToString();
    }

    private static NotificationLease ReadLease(SqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), ReadTime(reader, 2));

    private static NotificationDelivery ReadDelivery(SqlDataReader reader) => new()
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
        LastError = reader.IsDBNull(11) ? null : reader.GetString(11),
        IsCapped = reader.GetBoolean(12),
        Digest = reader.GetBoolean(5) && !reader.IsDBNull(13)
            ? new NotificationDigest
            {
                SuppressedDeliveries = reader.GetInt32(13),
                SuppressedSubjects = reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                Subjects = reader.IsDBNull(15) ? [] : SqlServerJobStore.Json.ReadRequiredStrings(reader.GetString(15)),
            }
            : null,
    };

    private async Task<string?> LockLeaseForDecisionAsync(SqlConnection connection, SqlTransaction transaction, string leaseToken, CancellationToken ct)
    {
        await using var command = new SqlCommand(_lockLeaseForDecision, connection, transaction);
        AddToken(command.Parameters, leaseToken);
        return await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>
    /// The lease token, compared exactly, trailing spaces included; one longer than any token is cut to the column's length,
    /// and so still matches none.
    /// </summary>
    private static void AddToken(SqlParameterCollection parameters, string leaseToken) =>
        Add(parameters, "token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);

    private static async Task<T?> ReadOptionalAsync<T>(SqlCommand command, Func<SqlDataReader, T> read, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
        return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? read(reader) : default;
    }
}
