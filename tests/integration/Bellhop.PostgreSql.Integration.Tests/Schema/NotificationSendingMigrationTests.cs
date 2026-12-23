using Bellhop.Notifications;
using Bellhop.PostgreSql.Schema;
using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 10, with deliveries in it, migrated to the sending columns of
/// version 11: the deliveries it had are due at once with no error, the writes of the release before, which leave the new
/// columns out, still work, and migrating again changes nothing.
/// </summary>
public sealed class NotificationSendingMigrationTests(PostgresServer server)
{
    private const int _pending = (int)NotificationDeliveryState.Pending;
    private const int _sent = (int)NotificationDeliveryState.Sent;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task ADatabaseAtVersionTen_MigratesToVersionEleven_ItsPendingDeliveriesAreDueAtOnceWithNoError_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ApplyUpToAsync(db, 10);
        var oldPending = await InsertInTheOldShapeAsync(db, _pending, "job-1");
        var oldSent = await InsertInTheOldShapeAsync(db, _sent, "job-2");
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(11, 12, 13, 14, 15, 16, 17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        var columns = await db.ColumnTypesAsync();
        (columns["notification_deliveries.next_attempt_at"], columns["notification_deliveries.last_error"]).Should().Be(("timestamp with time zone", "text"));
        (await db.ScalarAsync<string>("SELECT indexdef FROM pg_indexes WHERE schemaname = 'bellhop' AND indexname = 'notification_deliveries_due'"))
            .Should().EndWith("(next_attempt_at, id) WHERE (state = 0)", "the due index holds the pending deliveries only");
        var due = await store.GetDueNotificationDeliveriesAsync(10, Ct);
        due.Should().ContainSingle("a delivery the release before left pending is due at once; a sent one never").Which.Id.Should().Be(oldPending);
        due[0].Should().BeEquivalentTo(new { Subject = "job-1", Attempts = 1, LastError = (string?)null, Node = "old-node" });
        (await store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Select(d => d.Id).Should().Equal([oldSent, oldPending]);

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[10].Render("bellhop")}\nCOMMIT;");
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[10].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 11 applied again, twice, leaves the schema unchanged");
        (await store.GetDueNotificationDeliveriesAsync(10, Ct)).Select(d => d.Id).Should().Equal([oldPending], "applying it again leaves the rows as they were");
    }

    // A node of the release before runs on version 11 during a rolling upgrade; its insert and update name only the columns
    // of version 10.
    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task OnVersionEleven_TheReleaseBeforesInsertIsDueAtOnce_AndItsUpdateKeepsTheDueTimeAndError()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var inserted = await InsertInTheOldShapeAsync(db, _pending, "job-1");

        var due = await store.GetDueNotificationDeliveriesAsync(10, Ct);
        due.Select(d => d.Id).Should().Equal([inserted], "an insert without a due time is due at once");
        due[0].LastError.Should().BeNull();

        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromMinutes(5), Ct))!;
        var retried = (await store.UpdateNotificationDeliveryAsync(
            lease.Token,
            new() { Id = inserted, State = NotificationDeliveryState.Pending, Attempts = 2, RetryAfter = TimeSpan.FromHours(1), LastError = "The channel answered 503." },
            Ct))!;
        await db.ExecuteAsync(FormattableString.Invariant($"UPDATE bellhop.notification_deliveries SET state = {_sent}, attempts = 3, updated_at = now(), node = 'old-node' WHERE id = {inserted}"));

        var read = (await store.AllDeliveriesAsync(Ct)).Single();
        read.Should().BeEquivalentTo(new { State = NotificationDeliveryState.Sent, Attempts = 3, Node = "old-node" });
        (read.NextAttemptAt, read.LastError).Should().Be((retried.NextAttemptAt, "The channel answered 503."), "an update of the release before leaves the new columns as they were");
    }

    private static async Task ApplyUpToAsync(TestDatabase db, int version)
    {
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= version))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }
    }

    // The insert of the release before, with every column version 10 has and none of version 11.
    private static Task<long> InsertInTheOldShapeAsync(TestDatabase db, int state, string subject) =>
        db.ScalarAsync<long>(FormattableString.Invariant(
            $"""
            INSERT INTO bellhop.notification_deliveries (rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node)
            VALUES ('dead-letters', '{subject}', {state}, false, false, 1, now() - interval '1 hour', now() - interval '1 hour', 'old-node')
            RETURNING id
            """));
}
