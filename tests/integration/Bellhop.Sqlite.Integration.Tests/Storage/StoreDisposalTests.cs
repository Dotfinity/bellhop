using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// A disposed SQLite store: a call that would open a connection throws <see cref="ObjectDisposedException"/>, on the
/// store and on every store <c>ForNamespace</c> gave, instead of refilling the pool and holding the file again; a write
/// already running when the store is disposed ends with its own outcome.
/// </summary>
public sealed class StoreDisposalTests
{
    private static readonly TimeSpan _prompt = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Calls => new()
    {
        "GetJobAsync",
        "CreateJobAsync",
        "CreateJobInTransactionAsync",
        "MigrateAsync",
        "ForNamespace GetJobAsync",
        "ForNamespace CreateJobAsync",
    };

    private static NewJob Plain() => new("PlainJob", "{\"To\":\"ada\",\"Count\":1}", "default");

    [Theory]
    [Trait("Req", "TECH-42")]
    [MemberData(nameof(Calls))]
    public async Task ACallAfterDispose_ThrowsObjectDisposedException_AndLeavesTheFileFreeToDelete(string call)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var other = store.ForNamespace("other");
        await other.GetJobAsync(id, Ct);
        var app = await db.OpenAsync();
        var transaction = app.BeginTransaction();

        await store.DisposeAsync();
        Func<Task> act = call switch
        {
            "GetJobAsync" => () => store.GetJobAsync(id, Ct),
            "CreateJobAsync" => () => store.CreateJobAsync(Plain(), "client", Ct),
            "CreateJobInTransactionAsync" => () => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct),
            "MigrateAsync" => () => store.MigrateAsync(Ct),
            "ForNamespace GetJobAsync" => () => other.GetJobAsync(id, Ct),
            _ => () => other.CreateJobAsync(Plain(), "client", Ct),
        };

        await act.Should().ThrowAsync<ObjectDisposedException>();
        await transaction.DisposeAsync();
        await app.DisposeAsync();
        FluentActions.Invoking(() => File.Delete(db.FilePath)).Should().NotThrow("the call opened no connection that holds the file");
    }

    [Theory]
    [Trait("Req", "TECH-42")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteWaitingForTheWriteLockWhenTheStoreIsDisposed_EndsWithItsOwnOutcome(bool cancelled)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        await using var holder = await SqliteWriteLock.TakeAsync(db);
        var trace = await SqliteStatementTrace.AttachAsync(db.ConnectionString, connections: 2);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        trace.StartRecording();
        var write = Task.Run(() => store.CreateJobAsync(Plain(), "client", cancel.Token), Ct);
        await Eventually.Async(() => trace.HasRun("BEGIN"), "the write, holding the store's write gate, waits for SQLite's write lock", timeout: _prompt);

        await store.DisposeAsync();
        if (cancelled)
        {
            await cancel.CancelAsync();
        }
        else
        {
            await holder.ReleaseAsync();
        }

        if (cancelled)
        {
            await FluentActions.Awaiting(() => write.WaitAsync(_prompt, Ct)).Should().ThrowExactlyAsync<OperationCanceledException>(
                "the write's own cancellation, not the store's disposal, ends it");
        }
        else
        {
            (await write.WaitAsync(_prompt, Ct)).Outcome.Should().Be(JobCreationOutcome.Created, "the write began before the dispose");
        }
    }
}
