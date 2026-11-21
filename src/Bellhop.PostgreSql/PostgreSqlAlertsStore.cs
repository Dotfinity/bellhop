using Bellhop.Notifications;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql;

/// <summary>
/// The PostgreSQL store's notification lease, published rules and deliveries, in the tables migration 5 adds. Every
/// decision about the lease is made by the database's clock, <c>now()</c>.
/// </summary>
/// <remarks>
/// The lease is one row. A take inserts it, or replaces it only while it has expired, in one statement, so of two takes
/// racing for a free lease the second waits on the row and then finds it held. Every write under the lease first locks
/// the row FOR SHARE where it is held under the writer's token and unexpired, in the same statement or transaction as
/// the write: a take, renewal or release waits for that write to commit, and a write that waited for one of them reads
/// the row again and finds the lease gone. So a write lands only while its token holds the lease.
/// </remarks>
internal sealed class PostgreSqlAlertsStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _takeLease;
    private readonly string _renewLease;
    private readonly string _releaseLease;
    private readonly string _getLease;
    private readonly string _lockLease;
    private readonly string _upsertRuleSet;
    private readonly string _deleteRules;
    private readonly string _insertRules;
    private readonly string _getRules;
    private readonly string _createDelivery;
    private readonly string _updateDelivery;
    private readonly string _getDeliveries;

    public PostgreSqlAlertsStore(NpgsqlDataSource dataSource, string schema)
    {
        _dataSource = dataSource;
        var s = SchemaName.Quote(schema);
        var held = $"SELECT node FROM {s}.notification_lease WHERE id = 1 AND token = @token AND expires_at >= now() FOR SHARE";
        const string DeliveryColumns = "id, rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node";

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
            INSERT INTO {s}.notification_deliveries (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node)
            SELECT @rule, @subject, @state, @is_test, @is_digest, 0, now(), now(), lease.node FROM lease
            RETURNING {DeliveryColumns}
            """;

        _updateDelivery = $"""
            WITH lease AS ({held})
            UPDATE {s}.notification_deliveries AS d
            SET state = @state, attempts = @attempts, updated_at = now(), node = lease.node
            FROM lease
            WHERE d.id = @id AND d.state = {(int)NotificationDeliveryState.Pending}
            RETURNING d.id, d.rule, d.subject, d.state, d.is_test, d.is_digest, d.attempts, d.created_at, d.updated_at, d.node
            """;

        _getDeliveries = $"""
            SELECT {DeliveryColumns}
            FROM {s}.notification_deliveries
            WHERE id > @after
            ORDER BY id
            LIMIT @max_count
            """;
    }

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
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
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
        var deliveries = new List<NotificationDelivery>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            deliveries.Add(ReadDelivery(reader));
        }

        return deliveries;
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
    };

    private static async Task<T?> ReadOptionalAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? read(reader) : default;
    }

    private static void Add(NpgsqlParameterCollection parameters, string name, NpgsqlDbType type, object? value) =>
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
}
