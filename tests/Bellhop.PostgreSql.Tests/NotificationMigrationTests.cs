using Bellhop.Hosting;
using Bellhop.Notifications;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// A database the release before left at schema version 4, migrated to the notification tables of version 5: they are
/// added empty, the lease and the deliveries work on them at once, and migrating again changes nothing.
/// </summary>
public sealed class NotificationMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-127")]
    public async Task ADatabaseAtVersionFour_MigratesToVersionFive_WithEmptyNotificationTables_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= 4))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(5, 6, 7, 8, 9, 10, 11);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        var columns = await db.ColumnTypesAsync();
        columns["notification_lease.expires_at"].Should().Be("timestamp with time zone");
        columns["notification_rules.cooldown_ticks"].Should().Be("bigint");
        columns["notification_deliveries.id"].Should().Be("bigint");
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        (await store.GetNotificationRulesAsync(Ct)).Should().BeNull();
        (await store.GetNotificationDeliveriesAsync(0, 10, Ct)).Should().BeEmpty();

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[4].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 5 applied again leaves the schema unchanged");

        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromMinutes(1), Ct))!;
        (await store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = "r", Subject = "s" }, Ct)).Should().NotBeNull();
    }

    // The notifications migration is no longer the newest, so a node no longer starts on the schema without it (two
    // versions back); the window a rolling upgrade still has is the schema one version back, which has the tables.
    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-43")]
    [Trait("Req", "TECH-46")]
    public async Task AnAlertsNodeOnTheSchemaOneVersionBack_WithAutoMigrateOff_RunsAndTakesTheLease_AndKeepsItOnceTheMigrationIsApplied()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version < EmbeddedMigrations.ExpectedVersion))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await using var store = db.CreateStore();
        await using var node = JobNode.Create(
            store,
            client: false,
            configure: b => b.AddAlerts(a => a.AddRule(new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" })),
            configuration: new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = "false" },
            recordTimers: true);
        await node.Host.StartAsync(Ct);
        var interval = TimeSpan.FromSeconds(20);
        await Eventually.Async(() => node.Timers!.StartsOf(interval).Count >= 1, "the node's first notification check was done");

        node.Host.Node().State.Should().Be(NodeState.Running, "a node runs on the schema one version back");
        node.Logged("NotificationCheckFailed").Should().BeEmpty("the notification tables come with version 5, which the schema has");
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(node.Id);

        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[^1].Render("bellhop")}\nCOMMIT;");
        var checks = node.Timers!.StartsOf(interval).Count;
        node.Clock.Advance(interval);
        await Eventually.Async(() => node.Timers!.StartsOf(interval).Count > checks, "the node's next notification check was done");

        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(node.Id, "the migration leaves the lease with its holder");
        node.Logged("NotificationCheckFailed").Should().BeEmpty();
    }
}
