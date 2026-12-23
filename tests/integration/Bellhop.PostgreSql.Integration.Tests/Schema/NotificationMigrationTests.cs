using Bellhop.Hosting;
using Bellhop.Notifications;
using Bellhop.PostgreSql.Schema;
using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 4, migrated to the notification tables of version 5: they are
/// added empty, the lease and the deliveries work on them at once, and migrating again changes nothing. With AutoMigrate
/// off, an alerts node of this release refuses a schema older than the one it needs.
/// </summary>
public sealed class NotificationMigrationTests(PostgresServer server)
{
    /// <summary>The version of the dashboard launches, the oldest schema this release runs on.</summary>
    private const int _launches = 19;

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

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        var columns = await db.ColumnTypesAsync();
        columns["notification_lease.expires_at"].Should().Be("timestamp with time zone");
        columns["notification_rules.cooldown_ticks"].Should().Be("bigint");
        columns["notification_deliveries.id"].Should().Be("bigint");
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        (await store.GetNotificationRulesAsync(Ct)).Should().BeNull();
        (await store.AllDeliveriesAsync(Ct)).Should().BeEmpty();

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[4].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 5 applied again leaves the schema unchanged");

        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromMinutes(1), Ct))!;
        (await store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = "r", Subject = "s" }, Ct)).Should().NotBeNull();
    }

    // Every alerts pass of this release evaluates its rules on the rule versions and marks of 16, every heartbeat clears
    // 16's stop mark, a dashboard that requires API keys reads 17's keys, every running node writes its samples to 18's
    // table, and a dashboard's launches go to 19's table, so with AutoMigrate off a node refuses the schema before 19,
    // though it has the notification tables, and takes no lease there; a node started once the migrations are applied
    // runs and takes it.
    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-43")]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "TECH-46")]
    public async Task AnAlertsNodeOnTheSchemaBeforeTheLaunches_WithAutoMigrateOff_RefusesToStart_NamingTheVersions_AndRunsAndTakesTheLeaseOnceTheMigrationsAreApplied()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version < _launches))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await using (var refusedStore = db.CreateStore())
        await using (var refused = AlertsNode(refusedStore))
        {
            var schema = await refusedStore.GetSchemaAsync(Ct);
            (schema.StoredVersion, schema.MinimumVersion).Should().Be((_launches - 1, _launches), "this release needs the launches of 19");

            await FluentActions.Awaiting(() => refused.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage($"The store's schema is version {_launches - 1}, but this version of Bellhop needs version {EmbeddedMigrations.ExpectedVersion} or {_launches}, and Bellhop:AutoMigrate is false.*");
            refused.Host.Node().State.Should().Be(NodeState.StartupFailed);
            refused.Logged("NotificationLeaseTaken").Should().BeEmpty();
            (await refusedStore.GetNotificationLeaseAsync(Ct)).Should().BeNull("the refused node took no lease");
        }

        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version >= _launches))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await using var store = db.CreateStore();
        await using var node = AlertsNode(store);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(20)).Count >= 1, "the node's first notification check was done");

        node.Host.Node().State.Should().Be(NodeState.Running, "the node runs once the migrations are applied");
        node.Logged("NotificationCheckFailed").Should().BeEmpty();
        node.Logged("NotificationRulesEvaluated").Should().ContainSingle("the first check evaluated the rules, digest pass included");
        node.Logged("NotificationLeaseTaken").Should().ContainSingle();
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(node.Id);
    }

    private static JobNode AlertsNode(Bellhop.Storage.IJobStore store) => JobNode.Create(
        store,
        client: false,
        configure: b => b.AddAlerts(a => a.AddRule(new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" })),
        configuration: new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = "false" },
        recordTimers: true);
}
