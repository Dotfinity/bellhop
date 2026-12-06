using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// A store write waiting for SQLite's write lock while an application's transaction holds it: the wait ends when the
/// write's token is cancelled, or after the connection string's Default Timeout with SQLite's busy error, and leaves the
/// store's next write free to run once the lock is released.
/// </summary>
public sealed class WriteLockWaitTests
{
    // SQLite's result code for a database whose lock another connection holds.
    private const int _sqliteBusy = 5;

    // Well under the 30 seconds a connection waits for SQLite's write lock by default.
    private static readonly TimeSpan _prompt = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Plain() => new("PlainJob", "{\"To\":\"ada\",\"Count\":1}", "default");

    [Fact]
    [Trait("Req", "TECH-42")]
    [Trait("Req", "INV-101")]
    public async Task AWriteWaitingForTheWriteLock_ItsTokenCancelled_ThrowsOperationCanceled_AndTheNextWriteRunsOnceTheLockIsReleased()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        await using var app = await db.OpenAsync();
        var transaction = app.BeginTransaction();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromSeconds(1));

        var watch = Stopwatch.StartNew();
        var write = Task.Run(() => store.CreateJobAsync(Plain(), "client", cancel.Token), Ct);
        await FluentActions.Awaiting(() => write.WaitAsync(_prompt, Ct)).Should().ThrowAsync<OperationCanceledException>(
            "the wait for the lock sees the cancellation between its attempts, not only after the 30-second Default Timeout");
        var elapsed = watch.Elapsed;
        await transaction.RollbackAsync(Ct);
        await transaction.DisposeAsync();

        elapsed.Should().BeLessThan(_prompt);
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal(["0"], "the cancelled write wrote nothing");
        var next = await Task.Run(() => store.CreateJobAsync(Plain(), "client", Ct), Ct).WaitAsync(_prompt, Ct);
        next.Outcome.Should().Be(JobCreationOutcome.Created, "the cancelled write left the store's write gate free");
    }

    [Fact]
    [Trait("Req", "TECH-42")]
    [Trait("Req", "INV-101")]
    public async Task AWriteWaitingForTheWriteLock_WithADefaultTimeoutOfTwoSeconds_FailsWithSqliteBusyAfterIt_AndTheNextWriteRunsOnceTheLockIsReleased()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(connectionString: db.ConnectionString + ";Default Timeout=2");
        await store.MigrateAsync(Ct);
        await using var app = await db.OpenAsync();
        var transaction = app.BeginTransaction();

        var watch = Stopwatch.StartNew();
        var write = Task.Run(() => store.CreateJobAsync(Plain(), "client", Ct), Ct);
        var busy = await FluentActions.Awaiting(() => write.WaitAsync(_prompt, Ct)).Should().ThrowAsync<SqliteException>();
        var elapsed = watch.Elapsed;
        await transaction.RollbackAsync(Ct);
        await transaction.DisposeAsync();

        busy.Which.SqliteErrorCode.Should().Be(_sqliteBusy);
        elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.5), "the write waits for the configured two seconds, in attempts of one")
            .And.BeLessThan(_prompt);
        var next = await Task.Run(() => store.CreateJobAsync(Plain(), "client", Ct), Ct).WaitAsync(_prompt, Ct);
        next.Outcome.Should().Be(JobCreationOutcome.Created, "the failed write left the store's write gate free");
    }
}
