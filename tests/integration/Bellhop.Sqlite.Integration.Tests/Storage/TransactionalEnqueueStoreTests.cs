using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// The SQLite store creating a job in the application's own transaction on the store's file. The application's
/// transaction holds SQLite's write lock from its first write until it ends; the store's reads and idle claims run
/// beside it in write-ahead logging, and the create in it does not queue behind the store's own writers. A transaction
/// the store cannot write through is refused before anything is written.
/// </summary>
public sealed class TransactionalEnqueueStoreTests
{
    // Each job's rows: in the jobs table, its history and its index entries.
    private const string _jobRowCounts = """
        SELECT (SELECT count(*) FROM "bellhop_jobs") || ',' || (SELECT count(*) FROM "bellhop_job_transitions") || ','
            || (SELECT count(*) FROM "bellhop_job_index")
        """;

    // Well under the 30 seconds a connection waits for SQLite's write lock before it fails.
    private static readonly TimeSpan _prompt = TimeSpan.FromSeconds(5);

    private static readonly JobClaim _claim = new("worker", ["default"], ["PlainJob"], TimeSpan.FromMinutes(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Plain() => new("PlainJob", "{\"To\":\"ada\",\"Count\":1}", "default");

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task WhileTheApplicationsTransactionHoldsTheWriteLock_AClaimAndAReadReturnPromptly_WithoutTheJob_WhichIsClaimedOnceItCommits()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = app.BeginTransaction();
        var id = (await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct)).JobId;

        var watch = Stopwatch.StartNew();
        var claimed = await Task.Run(() => store.ClaimJobAsync(_claim, Ct), Ct).WaitAsync(_prompt, Ct);
        var read = await Task.Run(() => store.GetJobAsync(id, Ct), Ct).WaitAsync(_prompt, Ct);
        var elapsed = watch.Elapsed;

        (claimed, read).Should().Be(((ClaimedJob?)null, (JobInfo?)null), "the job is not there until the application commits");
        elapsed.Should().BeLessThan(_prompt, "neither waited for the application's write lock");

        await transaction.CommitAsync(Ct);

        (await store.ClaimJobAsync(_claim, Ct))!.Job.Id.Should().Be(id);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "SCN-113")]
    [Trait("Req", "TECH-37")]
    public async Task AJobCreatedInATransactionThatRollsBack_LeavesNoJobNoHistoryAndNothingToClaim()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var app = await db.OpenAsync();
        JobId id;
        await using (var transaction = app.BeginTransaction())
        {
            id = (await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct)).JobId;
            (await RowsAsync(app, transaction, "bellhop_job_transitions")).Should().Be(1, "the job's Created transition is written in the transaction");
            await transaction.RollbackAsync(Ct);
        }

        (await store.GetJobAsync(id, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(id, Ct)).Should().BeNull();
        (await store.ClaimJobAsync(_claim, Ct)).Should().BeNull();
        (await db.ReadAsync("SELECT (SELECT count(*) FROM \"bellhop_jobs\") || ',' || (SELECT count(*) FROM \"bellhop_job_transitions\")"))
            .Should().Equal(["0,0"]);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ACreateInTheTransaction_DoesNotQueueBehindAStoreWriteThatWaitsForTheTransactionsLock()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = app.BeginTransaction();
        await using (var order = new SqliteCommand("CREATE TABLE orders (id INTEGER PRIMARY KEY)", app, transaction))
        {
            await order.ExecuteNonQueryAsync(Ct);
        }

        var trace = await SqliteStatementTrace.AttachAsync(db.ConnectionString, connections: 2);
        trace.StartRecording();
        var outside = Task.Run(() => store.CreateJobAsync(Plain(), "client", Ct), Ct);
        await Eventually.Async(
            () => trace.HasRun("BEGIN"),
            "the store's write, holding the store's write gate, begins its transaction and waits for SQLite's write lock",
            timeout: _prompt);
        var inside = await Task.Run(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct), Ct).WaitAsync(_prompt, Ct);
        outside.IsCompleted.Should().BeFalse("the store's own write still waits for the application's transaction");
        await transaction.CommitAsync(Ct);
        var after = await outside.WaitAsync(_prompt, Ct);

        inside.Outcome.Should().Be(JobCreationOutcome.Created);
        after.Outcome.Should().Be(JobCreationOutcome.Created);
        (await store.GetJobAsync(inside.JobId, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.ClaimJobAsync(_claim, Ct))!.Job.Id.Should().Be(inside.JobId, "the job of the transaction committed first, so it was enqueued first");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ATransactionOfAnotherProvider_IsRefused_AndNothingIsWritten()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        using var transaction = new ForeignTransaction();

        var refused = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The transaction is a Bellhop.Storage.Conformance.Checks.ForeignTransaction, but the SQLite store writes only through a SqliteTransaction*nothing was written*");

        refused.Which.ParamName.Should().Be("transaction");
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal(["0"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ATransactionOnAnotherFile_IsRefused_NothingIsWrittenToEither_AndTheTransactionStaysUsable(bool migrated)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var elsewhere = SqliteTestDatabase.Create();
        if (migrated)
        {
            await elsewhere.CreateStore().MigrateAsync(Ct);
        }

        await elsewhere.ExecuteAsync("CREATE TABLE orders (id INTEGER PRIMARY KEY)");
        await using var app = await elsewhere.OpenAsync();
        await using var transaction = app.BeginTransaction();

        var refused = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The transaction is on a connection to a different database file than the SQLite store's*nothing was written*");

        refused.Which.ParamName.Should().Be("transaction");
        await using (var order = new SqliteCommand("INSERT INTO orders VALUES (1)", app, transaction))
        {
            (await order.ExecuteNonQueryAsync(Ct)).Should().Be(1, "the refusal leaves the application's transaction usable");
        }

        await transaction.CommitAsync(Ct);
        (await elsewhere.ReadAsync("SELECT count(*) FROM orders")).Should().Equal(["1"]);
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal(["0"]);
        if (migrated)
        {
            (await elsewhere.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal(["0"]);
        }
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("rolled back")]
    [InlineData("disposed")]
    [InlineData("connection closed")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ATransactionThatIsNoLongerOpen_IsRefused_AndNothingIsWritten(string ended)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var app = await db.OpenAsync();
        var transaction = app.BeginTransaction();
        switch (ended)
        {
            case "committed":
                await transaction.CommitAsync(Ct);
                break;
            case "rolled back":
                await transaction.RollbackAsync(Ct);
                break;
            case "disposed":
                await transaction.DisposeAsync();
                break;
            default:
                await app.CloseAsync();
                break;
        }

        var refused = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>();

        refused.Which.ParamName.Should().Be("transaction");
        refused.Which.Message.Should().Contain("nothing was written");
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal(["0"]);
        await transaction.DisposeAsync();
    }

    // A job's statements are its row, then its Created transition, then its index entries: a failure at the second or
    // the third leaves the earlier ones written in the application's transaction unless the store rolls them back.
    [Theory]
    [InlineData("bellhop_job_transitions")]
    [InlineData("bellhop_job_index")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-33")]
    public async Task AJobWriteFailingPartway_Throws_AndTheApplicationCommitsItsOwnRows_WithNothingOfTheJob(string failingTable)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = app.BeginTransaction();
        await ExecuteAsync(app, transaction, "CREATE TABLE orders (id INTEGER PRIMARY KEY)");
        await ExecuteAsync(app, transaction, "INSERT INTO orders VALUES (1)");
        // On the application's connection only, so the store's own connections write the table as usual.
        await ExecuteAsync(
            app, transaction, $"CREATE TEMP TRIGGER refuse AFTER INSERT ON main.\"{failingTable}\" BEGIN SELECT RAISE(ABORT, 'refused by the test'); END");

        var failure = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Tagged(), transaction, "client", Ct))
            .Should().ThrowAsync<SqliteException>();
        await ExecuteAsync(app, transaction, "INSERT INTO orders VALUES (2)");
        await transaction.CommitAsync(Ct);

        failure.Which.Message.Should().Contain("refused by the test", "the failure of the job's write is the one thrown");
        (await db.ReadAsync("SELECT count(*) FROM orders")).Should().Equal(["2"], "the application's rows, before and after the call, are kept");
        (await db.ReadAsync(_jobRowCounts)).Should().Equal(["0,0,0"], "no row of the failed job's write was committed with the application's");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-33")]
    public async Task TwoJobsCreatedInTheApplicationsTransaction_AreKeptWithItsOwnRows_WhenItCommits()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = await MigratedStoreAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = app.BeginTransaction();
        await ExecuteAsync(app, transaction, "CREATE TABLE orders (id INTEGER PRIMARY KEY)");
        await ExecuteAsync(app, transaction, "INSERT INTO orders VALUES (1)");

        var first = await store.CreateJobInTransactionAsync(Tagged(), transaction, "client", Ct);
        var second = await store.CreateJobInTransactionAsync(Tagged(), transaction, "client", Ct);
        await ExecuteAsync(app, transaction, "INSERT INTO orders VALUES (2)");
        await transaction.CommitAsync(Ct);

        (await db.ReadAsync("SELECT count(*) FROM orders")).Should().Equal(["2"]);
        (await db.ReadAsync(_jobRowCounts)).Should().Equal(["2,2,2"], "each job's row, Created transition and tag entry");
        foreach (var id in new[] { first.JobId, second.JobId })
        {
            (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
            (await store.GetJobHistoryAsync(id, Ct)).Should().ContainSingle();
        }
    }

    private static NewJob Tagged() => new("PlainJob", "{\"To\":\"ada\",\"Count\":1}", "default", tags: ["orders"]);

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        await using var command = new SqliteCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<SqliteJobStore> MigratedStoreAsync(SqliteTestDatabase db)
    {
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        return store;
    }

    private static async Task<long> RowsAsync(SqliteConnection connection, SqliteTransaction transaction, string table)
    {
        await using var command = new SqliteCommand($"SELECT count(*) FROM \"{table}\"", connection, transaction);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
