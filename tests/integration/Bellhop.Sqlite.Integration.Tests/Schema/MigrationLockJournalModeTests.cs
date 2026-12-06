using Microsoft.Extensions.Logging;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// A migration on a new file still in SQLite's default rollback journal, whose write lock another connection holds: it
/// waits for the lock as it does on a file in write-ahead logging, though turning that on needs the file to itself.
/// </summary>
public sealed class MigrationLockJournalModeTests
{
    private const int _migrationLockWaiting = 4200;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    public async Task NewFileInRollbackJournal_WriteLockHeld_TheMigrationLogsEvent4200_AndWaitsUntilItIsReleased()
    {
        await using var db = SqliteTestDatabase.Create();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var store = db.CreateStore(loggerFactory: factory);
        await using var holder = await SqliteWriteLock.TakeAsync(db, writeAheadLogging: false);

        var migration = Task.Run(() => store.MigrateAsync(Ct), Ct);
        await Eventually.Async(
            () => logs.Entries.Any(e => e.EventId.Id == _migrationLockWaiting) || migration.IsCompleted,
            "the migration waits for the write lock",
            timeout: TimeSpan.FromSeconds(10));
        migration.IsCompleted.Should().BeFalse("the migration waits as long as the lock is held");
        await holder.ReleaseAsync();

        (await migration).Select(m => m.Version).Should().Equal(1, 2, 3, 4, 5);
        logs.Entries.Where(e => e.EventId.Id == _migrationLockWaiting).Should().ContainSingle();
        (await db.ReadAsync("PRAGMA journal_mode")).Should().Equal("wal");
    }
}
