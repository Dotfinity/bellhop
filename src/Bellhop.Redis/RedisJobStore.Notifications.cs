using Bellhop.Notifications;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

// The notification lease, the published rules and the deliveries with their cooldowns, which every namespace shares.
internal sealed partial class RedisJobStore
{
    /// <summary>The most rule cooldowns, and the most subject cooldowns, one digest pass looks at; the rest wait for the next.</summary>
    private const int MaxCooldownsPerPass = 500;

    /// <inheritdoc/>
    /// <remarks>
    /// The lease is three fields of the store-wide notifications hash; the take-renew-release script checks and writes
    /// them in one step, and every write under the lease checks them in its own script. A token is the next of a counter,
    /// zero-padded to 19 digits, which no job's lease token, holding a hyphen, can equal.
    /// </remarks>
    public async Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        RequireRepresentable(now, leaseDuration, nameof(leaseDuration));
        var reply = await RedisScripts.NotificationLease.EvaluateAsync(
            database, [_keys.Notifications], now, "take", node, now + RedisText.Microseconds(leaseDuration)).ConfigureAwait(false);
        if (reply.IsNull)
        {
            return null;
        }

        var lease = (RedisValue[])reply!;
        return new NotificationLease((string)lease[0]!, (string)lease[1]!, RedisText.Time(RedisText.ParseInteger((string)lease[2]!)));
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        RequireRepresentable(now, leaseDuration, nameof(leaseDuration));
        var reply = await RedisScripts.NotificationLease.EvaluateAsync(
            database, [_keys.Notifications], now, "renew", leaseToken, now + RedisText.Microseconds(leaseDuration)).ConfigureAwait(false);
        return reply.IsNull ? null : RedisText.Time(RedisText.ParseInteger((string)reply!));
    }

    /// <inheritdoc/>
    public async Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var reply = await RedisScripts.NotificationLease.EvaluateAsync(database, [_keys.Notifications], now, "release", leaseToken).ConfigureAwait(false);
        return (long)reply == 1;
    }

    /// <inheritdoc/>
    public async Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var lease = await database.HashGetAsync(_keys.Notifications, ["token", "node", "expires"]).ConfigureAwait(false);
        if (lease[0].IsNull || RedisText.ParseInteger((string)lease[2]!) < now)
        {
            return null;
        }

        return new NotificationLease((string)lease[0]!, (string)lease[1]!, RedisText.Time(RedisText.ParseInteger((string)lease[2]!)));
    }

    /// <inheritdoc/>
    public async Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        PublishedNotificationRule.ValidateAll(rules, nameof(rules));
        ct.ThrowIfCancellationRequested();

        var ordered = rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal).ToList();
        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        RedisValue[] arguments = [leaseToken, RedisNotificationRecords.PackRules(ordered), ordered.Count, .. ordered.Select(r => (RedisValue)r.Rule.Name)];
        var reply = await RedisScripts.PublishNotificationRules.EvaluateAsync(database, _keys.NotificationKeys, now, arguments).ConfigureAwait(false);
        return (long)reply == 1;
    }

    /// <inheritdoc/>
    public async Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var fields = await database.HashGetAsync(_keys.NotificationRules, ["node", "at", "rules"]).ConfigureAwait(false);
        return fields[0].IsNull
            ? null
            : new NotificationRuleSet(
                (string)fields[0]!, RedisText.Time(RedisText.ParseInteger((string)fields[1]!)), RedisNotificationRecords.UnpackRules((string)fields[2]!));
    }

    /// <inheritdoc/>
    public async Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct)
    {
        NewNotificationDelivery.Validate(delivery, nameof(delivery));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        return await WriteDeliveryAsync(
            "given",
            leaseToken,
            delivery.Rule,
            delivery.Subject,
            RedisText.Integer((int)delivery.State),
            RedisNotificationRecords.Flags(delivery.IsTest, delivery.IsDigest),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        NotificationDeliveryUpdate.Validate(update, nameof(update));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var next = "";
        if (update.State == NotificationDeliveryState.Pending)
        {
            RequireRepresentable(now, update.RetryAfter, "the retry delay");
            next = RedisText.Integer(now + RedisText.Microseconds(update.RetryAfter));
        }

        var reply = await RedisScripts.WriteNotificationDelivery.EvaluateAsync(
            database,
            _keys.NotificationKeys,
            now,
            "update",
            leaseToken,
            RedisNotificationRecords.Id(update.Id),
            RedisText.Integer((int)update.State),
            RedisText.Integer(update.Attempts),
            next,
            update.LastError is null ? "" : "1",
            update.LastError ?? "").ConfigureAwait(false);
        return reply.IsNull ? null : RedisNotificationRecords.Delivery(reply);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var ids = await database.SortedSetRangeByScoreAsync(_keys.DeliveryIds, after, double.PositiveInfinity, Exclude.Start, take: maxCount).ConfigureAwait(false);
        return await ReadDeliveriesAsync(database, ids, static _ => true).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The pending deliveries are a set scored by their next attempt, whose members, ids zero-padded to 19 digits, order
    /// ties by id; the store reads its range up to its time, then the deliveries, and leaves out one written since that is
    /// no longer pending or due.
    /// </remarks>
    public async Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var ids = await database.SortedSetRangeByScoreAsync(_keys.DueDeliveries, double.NegativeInfinity, now, take: maxCount).ConfigureAwait(false);
        var due = RedisText.Time(now);
        return await ReadDeliveriesAsync(database, ids, d => d.State == NotificationDeliveryState.Pending && d.NextAttemptAt <= due).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The pending test delivery of each rule is kept by rule name, so the script that checks the published rule and the
    /// test delivery it names creates at most one, whichever node asks.
    /// </remarks>
    public async Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var reply = await RedisScripts.WriteNotificationDelivery.EvaluateAsync(
            database, _keys.NotificationKeys, now, "test", node, rule, NotificationDelivery.TestSubject).ConfigureAwait(false);
        return reply.IsNull ? null : RedisNotificationRecords.Delivery(reply);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        // Sent as ZRANGE ... BYSCORE REV: the client sends ZREVRANGEBYSCORE for a descending range, which the store does not use.
        var reply = await database.ExecuteAsync(
            "ZRANGE", state is { } one ? _keys.DeliveriesIn(one) : _keys.DeliveryIds, "+inf", "-inf", "BYSCORE", "REV", "LIMIT", 0, maxCount).ConfigureAwait(false);
        var ids = (RedisValue[])reply!;
        return await ReadDeliveriesAsync(database, ids, d => state is null || d.State == state).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The script that checks the lease reads the open cooldowns, decides, opens the cooldowns and creates the delivery
    /// in one step: subject cooldowns and rule cooldowns are store-wide hashes, and the deliveries that hold them open are
    /// read in that step.
    /// </remarks>
    public async Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct)
    {
        NotificationFiring.Validate(firing, nameof(firing));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        RequireRepresentable(now, firing.Cooldown, "the cooldown");
        var reply = await RedisScripts.WriteNotificationDelivery.EvaluateAsync(
            database,
            _keys.NotificationKeys,
            now,
            "fire",
            leaseToken,
            firing.Rule,
            firing.Subject,
            now + RedisText.Microseconds(firing.Cooldown),
            firing.MaxDeliveriesPerCooldown).ConfigureAwait(false);
        return reply.IsNull ? null : RedisNotificationRecords.Delivery(reply);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The rule cooldowns not yet ended are a store-wide set scored by their end; one pass looks at up to 500 of those
    /// whose end has come, and ends each in which nothing created Pending is still pending, with its digest. A pass also
    /// drops up to 500 subject cooldowns past their end that are closed.
    /// </remarks>
    public async Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var reply = await RedisScripts.WriteNotificationDelivery.EvaluateAsync(
            database, _keys.NotificationKeys, now, "digests", leaseToken, NotificationDelivery.DigestSubject, MaxCooldownsPerPass).ConfigureAwait(false);
        return reply.IsNull ? null : [.. ((RedisResult[])reply!).Select(RedisNotificationRecords.Delivery)];
    }

    private async Task<NotificationDelivery?> WriteDeliveryAsync(
        string mode, string leaseToken, string rule, string subject, string state, string flags, CancellationToken ct)
    {
        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.Notifications, ct).ConfigureAwait(false);
        var reply = await RedisScripts.WriteNotificationDelivery.EvaluateAsync(
            database, _keys.NotificationKeys, now, mode, leaseToken, rule, subject, state, flags).ConfigureAwait(false);
        return reply.IsNull ? null : RedisNotificationRecords.Delivery(reply);
    }

    /// <summary>The deliveries the ids name, in their order, that <paramref name="keep"/> accepts; one with no record is left out.</summary>
    private async Task<IReadOnlyList<NotificationDelivery>> ReadDeliveriesAsync(IDatabaseAsync database, RedisValue[] ids, Func<NotificationDelivery, bool> keep)
    {
        var reads = ids.Select(id => database.HashGetAsync(_keys.Deliveries, RedisNotificationRecords.Fields((string)id!))).ToList();
        var deliveries = new List<NotificationDelivery>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            if (RedisNotificationRecords.Delivery((string)ids[i]!, await reads[i].ConfigureAwait(false)) is { } delivery && keep(delivery))
            {
                deliveries.Add(delivery);
            }
        }

        return deliveries;
    }
}
