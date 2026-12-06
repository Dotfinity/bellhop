using System.Globalization;
using Bellhop.Notifications;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Notifications;

/// <summary>
/// What the PostgreSQL store's sending reads do with the columns and indexes migration 11 adds, beyond the checks shared
/// with the in-memory store (<see cref="NotificationStoreChecks"/>): deliveries due at one moment, and the indexes the
/// due and latest-by-state reads use once the table is large.
/// </summary>
public sealed class NotificationSendingStoreTests(PostgresServer server)
{
    private const string _dueIndex = "notification_deliveries_due";
    private const string _byStateIndex = "notification_deliveries_by_state";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The shared check cannot give two deliveries one due time on a clock that moves between statements; one statement can.
    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public async Task DeliveriesDueAtTheSameMoment_AreReadInIdOrder_AfterThoseDueBefore()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromMinutes(5), Ct))!;
        var ids = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add((await store.CreateNotificationDeliveryAsync(lease.Token, NotificationStoreChecks.Delivery($"job-{i}"), Ct))!.Id);
        }

        // Rewritten last to first, so their rows lie on the heap in the reverse of their id order.
        foreach (var id in Enumerable.Reverse(ids))
        {
            await db.ExecuteAsync(Invariant($"UPDATE bellhop.notification_deliveries SET next_attempt_at = now() - interval '1 hour' WHERE id = {id}"));
        }

        await db.ExecuteAsync(Invariant(
            $"""
            UPDATE bellhop.notification_deliveries SET next_attempt_at = '2026-01-01T00:00:00Z' WHERE id IN ({ids[0]}, {ids[1]}, {ids[2]});
            UPDATE bellhop.notification_deliveries SET next_attempt_at = '2025-12-31T23:59:59.999999Z' WHERE id = {ids[3]};
            """));

        var due = await store.GetDueNotificationDeliveriesAsync(10, Ct);

        due.Select(d => d.Id).Should().Equal([ids[3], ids[0], ids[1], ids[2]], "the earliest due comes first, and those due at one moment by id");
        due.Select(d => d.NextAttemptAt).Distinct().Should().HaveCount(2);
        (await store.GetDueNotificationDeliveriesAsync(2, Ct)).Select(d => d.Id).Should().Equal([ids[3], ids[0]]);
    }

    // The index scans are counted by the server per index. A session reports its counts when it ends, so each read runs on
    // a store of its own that is disposed before the counts are read.
    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-37")]
    public async Task OnALargeTable_TheDueReadUsesThePartialIndexOfPendingDeliveries_AndTheLatestFailedReadTheIndexByState()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        await SeedAsync(db);
        (await IdsWithoutIndexesAsync(db, "SELECT id FROM bellhop.notification_deliveries WHERE state = 0")).Should().HaveCount(2000);
        var expectedDue = await IdsWithoutIndexesAsync(db, "SELECT id FROM bellhop.notification_deliveries WHERE state = 0 AND next_attempt_at <= now() ORDER BY next_attempt_at, id LIMIT 20");
        var expectedFailed = await IdsWithoutIndexesAsync(db, "SELECT id FROM bellhop.notification_deliveries WHERE state = 3 ORDER BY id DESC LIMIT 50");
        var dueBefore = await IndexScansAsync(db, _dueIndex);
        var byStateBefore = await IndexScansAsync(db, _byStateIndex);

        await using (var sender = db.CreateStore())
        {
            (await sender.GetDueNotificationDeliveriesAsync(20, Ct)).Select(d => d.Id).Should().Equal(expectedDue);
        }

        await WaitForIndexScansAsync(db, _dueIndex, dueBefore, "the due read");
        (await IndexScansAsync(db, _byStateIndex)).Should().Be(byStateBefore, "the due read uses only the index of the pending deliveries");

        await using (var dashboard = db.CreateStore())
        {
            (await dashboard.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Failed, 50, Ct)).Select(d => d.Id).Should().Equal(expectedFailed);
        }

        await WaitForIndexScansAsync(db, _byStateIndex, byStateBefore, "the latest failed read");
    }

    /// <summary>
    /// Seeds 100,000 deliveries: mostly sent, one in a hundred failed, and 2,000 pending, half of them due over the last
    /// day and half due over the next one.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db)
    {
        await db.ExecuteAsync(
            """
            INSERT INTO bellhop.notification_deliveries (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node, next_attempt_at, last_error)
            SELECT 'dead-letters', 'job-' || g, s.state, false, false, 1, now() - interval '2 days', now() - interval '2 days', 'seed',
                CASE WHEN s.state = 0 AND g % 2 = 0 THEN now() - (g % 86400) * interval '1 second'
                     WHEN s.state = 0 THEN now() + (g % 86400 + 60) * interval '1 second'
                     ELSE now() - interval '2 days' END,
                CASE WHEN s.state = 3 THEN 'The channel answered 503.' END
            FROM generate_series(1, 100000) AS g
            CROSS JOIN LATERAL (SELECT CASE WHEN g % 50 = 0 THEN 0 WHEN g % 100 = 1 THEN 3 ELSE 1 END AS state) AS s;

            ANALYZE bellhop.notification_deliveries;
            """);
    }

    private static async Task<long> IndexScansAsync(TestDatabase db, string index) =>
        await db.ScalarAsync<long>($"SELECT coalesce(idx_scan, 0) FROM pg_stat_user_indexes WHERE schemaname = 'bellhop' AND indexrelname = '{index}'");

    private static async Task WaitForIndexScansAsync(TestDatabase db, string index, long before, string read)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await IndexScansAsync(db, index) <= before)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "{0} scans {1}; the server counted no scan of it within 30 s", read, index);
            await Task.Delay(50, Ct);
        }
    }

    // The test's own reads scan the table, not the indexes, so the server counts only the store's index scans.
    private static async Task<IReadOnlyList<long>> IdsWithoutIndexesAsync(TestDatabase db, string sql)
    {
        await using var connection = await db.OpenAsync();
        await using (var settings = new NpgsqlCommand("SET enable_indexscan = off; SET enable_indexonlyscan = off; SET enable_bitmapscan = off", connection))
        {
            await settings.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var ids = new List<long>();
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    private static string Invariant(FormattableString sql) => sql.ToString(CultureInfo.InvariantCulture);
}
