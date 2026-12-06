using Bellhop.Sqlite.Schema;
using Microsoft.Extensions.Logging;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// Migrations on one SQLite file serialised by SQLite's write lock: each migration runs in a write transaction
/// (<c>BEGIN IMMEDIATE</c>) and reads the stored version again inside it. The lock is held by a connection of the test's
/// own, so a migration's wait is watched through the event it logs, and ends when the test releases the lock.
/// </summary>
public sealed class MigrationLockTests
{
    private const int _migrationLockWaiting = 4200;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    public async Task TwoStoresMigratingOneFileAtOnce_BothWaitForTheWriteLock_ThenEachMigrationIsAppliedByOneOfThem()
    {
        await using var db = SqliteTestDatabase.Create();
        var firstLogs = new CapturingLoggerProvider();
        var secondLogs = new CapturingLoggerProvider();
        using var firstFactory = LoggerFactory.Create(b => b.AddProvider(firstLogs));
        using var secondFactory = LoggerFactory.Create(b => b.AddProvider(secondLogs));
        var stores = new[] { db.CreateStore(loggerFactory: firstFactory), db.CreateStore(loggerFactory: secondFactory) };
        await using var holder = await SqliteWriteLock.TakeAsync(db);

        var migrations = stores.Select(s => Task.Run(() => s.MigrateAsync(Ct), Ct)).ToList();
        await Eventually.Async(
            () => Waits(firstLogs).Count == 1 && Waits(secondLogs).Count == 1,
            "both migrations wait for the write lock",
            timeout: TimeSpan.FromSeconds(30));
        migrations.Should().OnlyContain(m => !m.IsCompleted, "neither migrates while another connection holds the write lock");
        await holder.ReleaseAsync();
        var results = await Task.WhenAll(migrations);

        // Both read version 0 first; which one takes each migration's lock first is a race.
        results.SelectMany(r => r).Select(m => m.Version).Order().Should().Equal(
            [1, 2, 3, 4, 5], "each migration is applied once, as the other reads the version again inside its write transaction");
        Waits(firstLogs).Should().ContainSingle();
        Waits(secondLogs).Should().ContainSingle();
        (await stores[0].GetSchemaAsync(Ct)).StoredVersion.Should().Be(5);
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    public async Task MigrationFindingTheWriteLockHeld_LogsEvent4200OnceWithThePrefix_AndWaitsUntilItIsReleased_ThenApplies()
    {
        await using var db = SqliteTestDatabase.Create();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var store = db.CreateStore(o => o.TablePrefix = "orders_jobs", loggerFactory: factory);
        await using var holder = await SqliteWriteLock.TakeAsync(db);

        var migration = Task.Run(() => store.MigrateAsync(Ct), Ct);
        await Eventually.Async(() => Waits(logs).Count > 0, "the migration waits for the write lock", timeout: TimeSpan.FromSeconds(30));

        // Each attempt at the lock lasts about a second; holding it for a few of them shows the wait is logged once.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        migration.IsCompleted.Should().BeFalse("the migration waits as long as the lock is held");
        await holder.ReleaseAsync();
        var applied = await migration;

        applied.Select(m => m.Version).Should().Equal(1, 2, 3, 4, 5);
        var waiting = Waits(logs).Should().ContainSingle("the wait is logged once per migration, however many attempts it takes").Subject;
        (waiting.EventId.Name, waiting.Level, waiting.Value("TablePrefix")).Should().Be(("SqliteMigrationLockWaiting", LogLevel.Information, "orders_jobs"));
        waiting.Message.Should().Contain("\"orders_jobs\"");
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(5);
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    public async Task AnotherConnectionMigratesWhileTheStoreWaits_TheStoreReadsTheVersionAgainUnderTheLock_AndAppliesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var store = db.CreateStore(loggerFactory: factory);
        await using var holder = await SqliteWriteLock.TakeAsync(db);
        await holder.ExecuteAsync(string.Concat(EmbeddedMigrations.All.Select(m => m.Render("bellhop"))));

        var migration = Task.Run(() => store.MigrateAsync(Ct), Ct);
        await Eventually.Async(() => Waits(logs).Count > 0, "the migration waits for the write lock", timeout: TimeSpan.FromSeconds(30));
        await holder.CommitAsync();

        (await migration).Should().BeEmpty("the version it read before the lock was 0, and 5 once it held the lock");
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(5);
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    public async Task WaitForTheLockCancelled_Throws_AndLeavesNothingHeld_SoTheNextMigrationApplies()
    {
        await using var db = SqliteTestDatabase.Create();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var store = db.CreateStore(loggerFactory: factory);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using (var holder = await SqliteWriteLock.TakeAsync(db))
        {
            var migration = Task.Run(() => store.MigrateAsync(cancel.Token), Ct);
            await Eventually.Async(() => Waits(logs).Count > 0, "the migration waits for the write lock", timeout: TimeSpan.FromSeconds(30));

            await cancel.CancelAsync();

            await FluentActions.Awaiting(() => migration).Should().ThrowAsync<OperationCanceledException>();
            await holder.ReleaseAsync();
        }

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(0, "the cancelled migration applied nothing");
        (await db.CreateStore().MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(1, 2, 3, 4, 5);
    }

    private static List<LogEntry> Waits(CapturingLoggerProvider logs) =>
        [.. logs.Entries.Where(e => e.EventId.Id == _migrationLockWaiting)];
}
