using Npgsql;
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

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(5, 6, 7, 8, 9, 10, 11, 12, 13, 14);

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

    // This release's job statements need schema 13, its minimum, so with AutoMigrate off a node starts on it. The
    // notification checks need 14's rule cooldowns for the digest pass, so on 13 they fail, as warnings, and they succeed
    // once 14 is applied, without a restart.
    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-43")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    public async Task AnAlertsNodeOnTheSchemaOneVersionBack_WithAutoMigrateOff_StartsAndRuns_WithFailingNotificationChecks_WhichSucceedOnceTheMigrationIsApplied()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version < EmbeddedMigrations.ExpectedVersion))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await using var store = db.CreateStore();
        var schema = await store.GetSchemaAsync(Ct);
        (schema.StoredVersion, schema.MinimumVersion).Should().Be((EmbeddedMigrations.ExpectedVersion - 1, 13), "this release still runs on schema 13");
        await using var node = AlertsNode(store);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => node.Timers!.StartsOf(TimeSpan.FromSeconds(20)).Count >= 1, "the node's first notification check was done");

        node.Host.Node().State.Should().Be(NodeState.Running, "the node runs on the schema one version back");
        var failed = node.Logged("NotificationCheckFailed").Single();
        (failed.EventId.Id, failed.Level).Should().Be((1038, Microsoft.Extensions.Logging.LogLevel.Warning));
        failed.Exception.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UndefinedTable, "the rule cooldowns come with 14");
        node.Logged("NotificationRulesEvaluated").Should().BeEmpty();

        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[^1].Render("bellhop")}\nCOMMIT;");
        var interval = TimeSpan.FromSeconds(20);
        var done = node.Timers!.StartsOf(interval).Count;
        node.Clock.Advance(interval);
        await Eventually.Async(() => node.Timers!.StartsOf(interval).Count > done, "the node's next notification check was done");

        node.Logged("NotificationRulesEvaluated").Should().ContainSingle("the first check after the migration succeeded");
        node.Logged("NotificationCheckRecovered").Should().ContainSingle().Which.EventId.Id.Should().Be(1040);
        node.Logged("NotificationLeaseTaken").Should().ContainSingle("the node kept the lease it took on 13");
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(node.Id);
    }

    [Fact]
    [Trait("Req", "REQ-43")]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "TECH-46")]
    public async Task AnAlertsNodeOnASchemaOlderThan13_WithAutoMigrateOff_RefusesToStart_NamingTheVersions()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version < 13))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        await using var store = db.CreateStore();
        await using var node = AlertsNode(store);

        await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"The store's schema is version 12, but this version of Bellhop needs version {EmbeddedMigrations.ExpectedVersion} or 13,*");
        node.Logged("NotificationLeaseTaken").Should().BeEmpty();
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
    }

    private static JobNode AlertsNode(Bellhop.Storage.IJobStore store) => JobNode.Create(
        store,
        client: false,
        configure: b => b.AddAlerts(a => a.AddRule(new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" })),
        configuration: new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = "false" },
        recordTimers: true);
}
