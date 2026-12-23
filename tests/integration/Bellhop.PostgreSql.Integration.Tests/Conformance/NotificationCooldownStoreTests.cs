using System.Globalization;
using Bellhop.Notifications;
using Bellhop.Storage.Conformance;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store's decision of a rule's firing and its digests of ended rule cooldowns, in the columns and table
/// migration 14 adds, judged by the database's clock: it runs the conformance suite's
/// <see cref="NotificationCooldownConformance"/>, each test on a database of its own. Also what only this store can
/// show: a firing and a digest pass wait for a write under the lease that is in flight, and decide on what it committed.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class NotificationCooldownStoreTests(PostgresServer server) : NotificationCooldownConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    // A send outcome in flight holds the lease row FOR SHARE, as UpdateNotificationDeliveryAsync's write does. A race rarely
    // lands a firing inside it, so the test holds one open: the firing must wait for it, then see the failure it committed.
    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task AFiring_WaitsForASendOutcomeInFlight_AndDecidesOnTheFailureItCommitted()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var (db, store) = (postgres.Db, postgres.Store);
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var opener = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 10);
        var evaluation = await RuleFirings.StartAsync(store, lease.Token, NotificationCooldownStoreChecks.RuleName, cap: 10);
        await RuleFirings.MissAsync(store, "a");
        await postgres.SettleAsync(Ct);
        await using var outcome = await db.OpenAsync();
        await using var transaction = await outcome.BeginTransactionAsync(Ct);
        await ExecuteAsync(outcome, transaction, Invariant(
            $"""
            SELECT node FROM bellhop.notification_lease WHERE id = 1 AND token = '{lease.Token}' FOR SHARE;
            UPDATE bellhop.notification_deliveries SET state = {(int)NotificationDeliveryState.Failed}, attempts = 5, updated_at = now() WHERE id = {opener.Id};
            """));

        var firing = Task.Run(() => RuleFirings.EvaluateAsync(store, lease.Token, evaluation), Ct);
        await WaitForLockWaitAsync(db, "the firing waits for the send outcome that holds the lease row");
        firing.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync(Ct);

        NotificationCooldownStoreChecks.Kind((await firing)!.Single()).Should().Be(
            NotificationCooldownStoreChecks.Pending, "the firing decided once the failure had committed, and the failure closed a's subject cooldown");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task ADigestPass_WaitsForASendOutcomeInFlight_AndEndsTheRuleCooldownItsSendLetEnd()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var (db, store) = (postgres.Db, postgres.Store);
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var opener = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1);
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", cap: 1);
        await postgres.PassTimeAsync(NotificationCooldownStoreChecks.Cooldown, Ct);
        await using var outcome = await db.OpenAsync();
        await using var transaction = await outcome.BeginTransactionAsync(Ct);
        await ExecuteAsync(outcome, transaction, Invariant(
            $"""
            SELECT node FROM bellhop.notification_lease WHERE id = 1 AND token = '{lease.Token}' FOR SHARE;
            UPDATE bellhop.notification_deliveries SET state = {(int)NotificationDeliveryState.Sent}, attempts = 1, updated_at = now() WHERE id = {opener.Id};
            """));

        var pass = Task.Run(() => store.CreateNotificationDigestsAsync(lease.Token, Ct), Ct);
        await WaitForLockWaitAsync(db, "the digest pass waits for the send outcome that holds the lease row");
        pass.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync(Ct);

        var digest = (await pass).Should().ContainSingle("the pass decided once the send had committed, and nothing created in the rule cooldown was pending").Subject;
        NotificationCooldownStoreChecks.ExpectDigest(digest, NotificationCooldownStoreChecks.RuleName, 1, 1, "b");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task ADigestPass_RemovesTheRuleCooldownsItEnded_AndKeepsTheOpenOnes()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var (db, store) = (postgres.Db, postgres.Store);
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        await NotificationCooldownStoreChecks.SendAsync(store, lease, (await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "ended")).Id);
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", 1, "ended");
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "still-pending");
        await NotificationCooldownStoreChecks.SendAsync(store, lease, (await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "nothing-capped")).Id);
        await postgres.PassTimeAsync(NotificationCooldownStoreChecks.Cooldown, Ct);
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "open");
        (await RuleCooldownsAsync(db)).Should().Equal("ended", "nothing-capped", "open", "still-pending");

        (await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Select(d => d.Rule).Should().Equal(["ended"], "only the ended one capped something");

        (await RuleCooldownsAsync(db)).Should().Equal(["open", "still-pending"], "an ended rule cooldown's row goes, with or without a digest");
    }

    private static async Task<IReadOnlyList<string>> RuleCooldownsAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT rule FROM bellhop.notification_rule_cooldowns ORDER BY rule", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rules = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rules.Add(reader.GetString(0));
        }

        return rules;
    }

    private static Task WaitForLockWaitAsync(TestDatabase db, string what) =>
        Polling.UntilAsync(
            async () => await db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            what,
            TimeSpan.FromSeconds(10));

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static string Invariant(FormattableString sql) => sql.ToString(CultureInfo.InvariantCulture);
}
