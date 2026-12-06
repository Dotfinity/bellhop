using System.Data;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// The SQL Server store creating a job inside the application's own transaction: the job and its history exist only
/// once the application commits; a transaction the store cannot write through is refused before anything is written;
/// and a unique key taken in the transaction is held. Each runs with READ_COMMITTED_SNAPSHOT off, SQL Server's default,
/// and on, Azure SQL Database's.
/// </summary>
public sealed class TransactionalEnqueueStoreTests(SqlServerServer server)
{
    private const string _payload = "{\"To\":\"ada\",\"Count\":1}";
    private const string _key = "order-7";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    // Far longer than a read or a claim takes; a call that waited for the application's transaction would take as long
    // as the test keeps it open.
    private static readonly TimeSpan _noWait = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<bool> Snapshots => [false, true];

    private static NewJob Plain(string? key = null, TimeSpan? delay = null) =>
        new("PlainJob", _payload, "default", delay: delay, uniqueKey: key);

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], _lease);

    [Theory]
    [MemberData(nameof(Snapshots))]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-40")]
    public async Task AJobCreatedInTheTransaction_IsInvisible_AndUnclaimable_UntilTheApplicationCommits(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = db.CreateStore(applicationName: "worker");
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);

        var creation = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);

        creation.Outcome.Should().Be(JobCreationOutcome.Created);
        (await other.GetJobAsync(creation.JobId, Ct).WaitAsync(_noWait, Ct)).Should().BeNull("another session cannot see an uncommitted job, and does not wait for it");
        (await other.ClaimJobAsync(Claim(), Ct).WaitAsync(_noWait, Ct)).Should().BeNull("no worker claims a job whose transaction is open");

        await transaction.CommitAsync(Ct);

        var job = (await other.GetJobAsync(creation.JobId, Ct))!;
        (job.State, job.Name, job.Queue, job.Payload).Should().Be((JobState.Enqueued, "PlainJob", "default", _payload));
        (await other.GetJobHistoryAsync(creation.JobId, Ct))!.Select(t => (t.From, t.To, t.Reason, t.Node))
            .Should().Equal((null, JobState.Enqueued, JobTransitionReason.Created, "client"));
        (await other.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(creation.JobId, "a worker claims it once it is committed");
    }

    [Theory]
    [MemberData(nameof(Snapshots))]
    [Trait("Req", "INV-101")]
    [Trait("Req", "SCN-113")]
    public async Task AJobCreatedInATransactionThatRollsBack_LeavesNoJob_NoHistory_AndNothingToClaim(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        var creation = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);

        await transaction.RollbackAsync(Ct);

        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.job_transitions")).Should().Be(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.job_index")).Should().Be(0);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        (await store.CreateJobAsync(Plain(_key), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created, "the rolled-back job held no key");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    public async Task AScheduledJobCreatedInTheTransaction_IsStoredScheduled_OnceItCommits()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var at = (await db.NowAsync()).AddDays(1);
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);

        var creation = await store.CreateJobInTransactionAsync(Plain(delay: TimeSpan.FromDays(1)), transaction, "client", Ct);
        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull();
        await transaction.CommitAsync(Ct);

        var stored = (await store.GetJobAsync(creation.JobId, Ct))!;
        stored.State.Should().Be(JobState.Scheduled);
        stored.ScheduledAt.Should().BeCloseTo(at, TimeSpan.FromMinutes(1));
    }

    [Fact]
    [Trait("Req", "INV-101")]
    public async Task ACommitThatFailsAsTheSessionEnded_LeavesNoJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        var creation = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);

        await db.KillAsync(app.ServerProcessId);

        await FluentActions.Awaiting(() => transaction.CommitAsync(Ct)).Should().ThrowAsync<Exception>();
        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-33")]
    public async Task ATransactionOfAnotherProvider_IsRefused_AndNothingIsWritten()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        using var transaction = new ForeignTransaction();

        var refused = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The transaction is a Bellhop.Storage.Conformance.Checks.ForeignTransaction, but the SQL Server store writes only through a SqlTransaction*nothing was written*");

        refused.Which.ParamName.Should().Be("transaction");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "INV-101")]
    public async Task ATransactionOnAnotherDatabase_IsRefused_NothingIsWrittenToEither_AndTheTransactionStaysUsable(bool migrated)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var elsewhere = await server.CreateDatabaseAsync();
        if (migrated)
        {
            await using var migrating = await elsewhere.CreateMigratedStoreAsync();
        }

        await using var app = await elsewhere.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);

        await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("The transaction is on a connection to a different database*nothing was written*");

        await using (var command = new SqlCommand("CREATE TABLE orders (id int PRIMARY KEY); INSERT INTO orders VALUES (1);", app, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        await transaction.CommitAsync(Ct);
        (await elsewhere.ScalarAsync<int>("SELECT COUNT(*) FROM orders")).Should().Be(1, "the application's transaction was left usable");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0);
        if (migrated)
        {
            (await elsewhere.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0);
        }
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("rolled back")]
    [InlineData("disposed")]
    [Trait("Req", "INV-101")]
    public async Task ATransactionThatIsNoLongerOpen_IsRefused_AndNothingIsWritten(string ended)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        switch (ended)
        {
            case "committed":
                await transaction.CommitAsync(Ct);
                break;
            case "rolled back":
                await transaction.RollbackAsync(Ct);
                break;
            default:
                await transaction.DisposeAsync();
                break;
        }

        await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("The transaction has completed*nothing was written*");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0);
        await transaction.DisposeAsync();
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ASecondCreateOfTheKeyInTheSameTransaction_FindsTheFirstAsItsHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);

        var first = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);
        var second = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);
        await transaction.CommitAsync(Ct);

        (first.Outcome, second.Outcome, second.JobId).Should().Be((JobCreationOutcome.Created, JobCreationOutcome.Duplicate, first.JobId));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ACreateOfTheKeyOutsideWaitsForTheTransaction_AndFindsTheKeyHeldAfterACommit_OrFreeAfterARollback(bool readCommittedSnapshot, bool commit)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var store = await db.CreateMigratedStoreAsync();
        await using var outsider = db.CreateStore(applicationName: "outsider");
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        var inside = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);

        var outside = Task.Run(() => outsider.CreateJobAsync(Plain(_key), "other", Ct), Ct);
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(app.ServerProcessId)).Count > 0, "the outside create waits on the key the transaction took");
        outside.IsCompleted.Should().BeFalse();

        if (commit)
        {
            await transaction.CommitAsync(Ct);
        }
        else
        {
            await transaction.RollbackAsync(Ct);
        }

        var creation = await outside;
        if (commit)
        {
            creation.Should().BeEquivalentTo(new JobCreation(inside.JobId, JobCreationOutcome.Duplicate));
        }
        else
        {
            creation.Outcome.Should().Be(JobCreationOutcome.Created);
            creation.JobId.Should().NotBe(inside.JobId);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(1);
    }

    /// <summary>
    /// The store's documented limit: its in-transaction create works within a savepoint, so a lost race on the unique
    /// index rolls back only its own writes, but under the application's <c>SET XACT_ABORT ON</c> that error dooms the
    /// whole transaction and the call fails with it. The race is lost only where the create cannot see the other
    /// transaction's uncommitted holder and does not wait for it: with READ_COMMITTED_SNAPSHOT on.
    /// </summary>
    [Theory]
    [InlineData(true, true, "fails")]
    [InlineData(true, false, "duplicate")]
    [InlineData(false, true, "duplicate")]
    [InlineData(false, false, "duplicate")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ACreateInTheTransactionThatLosesTheKeyToAnotherTransaction_AnswersTheHolder_UnlessXactAbortDoomsTheTransaction(
        bool readCommittedSnapshot, bool xactAbort, string expected)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync("CREATE TABLE dbo.orders (id int PRIMARY KEY);");
        await using var holderSession = await db.OpenAsync();
        await using var holding = (SqlTransaction)await holderSession.BeginTransactionAsync(Ct);
        var holder = await store.CreateJobInTransactionAsync(Plain(_key), holding, "client", Ct);
        await using var app = await db.OpenAsync();
        if (xactAbort)
        {
            await using var set = new SqlCommand("SET XACT_ABORT ON;", app);
            await set.ExecuteNonQueryAsync(Ct);
        }

        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        await using (var order = new SqlCommand("INSERT INTO dbo.orders VALUES (1);", app, transaction))
        {
            await order.ExecuteNonQueryAsync(Ct);
        }

        var create = Task.Run(() => store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct), Ct);
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(holderSession.ServerProcessId)).Count > 0, "the create waits for the other transaction's key");
        await holding.CommitAsync(Ct);

        if (expected == "fails")
        {
            var failed = await FluentActions.Awaiting(() => create).Should().ThrowAsync<SqlException>();
            failed.Which.Number.Should().Be(2601, "the unique index refused the job");
            await FluentActions.Awaiting(() => transaction.CommitAsync(Ct)).Should().ThrowAsync<Exception>("the error doomed the application's transaction");
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.orders")).Should().Be(0, "the application's own write went with it");
        }
        else
        {
            (await create).Should().BeEquivalentTo(new JobCreation(holder.JobId, JobCreationOutcome.Duplicate));
            await transaction.CommitAsync(Ct);
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.orders")).Should().Be(1, "the application's transaction stayed usable");
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(1);
    }

    /// <summary>
    /// The lost race is recognised by the error's number and the statement that raised it, not by the error's text, which
    /// SQL Server writes in the language the application's session has set.
    /// </summary>
    [Theory]
    [InlineData("Deutsch")]
    [InlineData("Français")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ACreateInTheTransactionThatLosesTheKeyToAnotherTransaction_AnswersTheHolder_InAnySessionLanguage(string language)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot: true);
        await using var store = await db.CreateMigratedStoreAsync();
        await using var holderSession = await db.OpenAsync();
        await using var holding = (SqlTransaction)await holderSession.BeginTransactionAsync(Ct);
        var holder = await store.CreateJobInTransactionAsync(Plain(_key), holding, "client", Ct);
        await using var app = await db.OpenAsync();
        // Not a parameter: SqlClient would run the command through sp_executesql, and the setting would end with it.
        await using (var set = new SqlCommand($"SET LANGUAGE N'{language}'; SELECT @@LANGUAGE;", app))
        {
            (await set.ExecuteScalarAsync(Ct)).Should().Be(language);
        }

        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        var create = Task.Run(() => store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct), Ct);
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(holderSession.ServerProcessId)).Count > 0, "the create waits for the other transaction's key");
        await holding.CommitAsync(Ct);

        (await create).Should().BeEquivalentTo(new JobCreation(holder.JobId, JobCreationOutcome.Duplicate));
        await transaction.CommitAsync(Ct);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(1);
    }

    /// <summary>
    /// A create cut short between its writes, here by its token while a write waits for another session's lock, keeps
    /// none of them in the application's transaction: SQL Server ends only the batch, so the store rolls back to the
    /// create's savepoint, and the transaction stays usable. Under the application's <c>SET XACT_ABORT ON</c> SQL Server
    /// rolls back the whole transaction itself, and its commit fails.
    /// </summary>
    [Theory]
    [InlineData("job_transitions", false)]
    [InlineData("job_index", false)]
    [InlineData("job_transitions", true)]
    [Trait("Req", "INV-101")]
    public async Task ACreateInTheTransactionCancelledBetweenItsWrites_LeavesNoPartOfTheJob_AndTheTransactionUsable_UnlessXactAbortEndsIt(
        string blockedTable, bool xactAbort)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync("CREATE TABLE dbo.orders (id int PRIMARY KEY);");
        await using var blocker = await db.OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync(Ct);
        await using (var hold = new SqlCommand($"SELECT COUNT(*) FROM bellhop.{blockedTable} WITH (TABLOCKX, HOLDLOCK);", blocker, blocking))
        {
            await hold.ExecuteScalarAsync(Ct);
        }

        await using var app = await db.OpenAsync();
        if (xactAbort)
        {
            await using var set = new SqlCommand("SET XACT_ABORT ON;", app);
            await set.ExecuteNonQueryAsync(Ct);
        }

        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        await using (var order = new SqlCommand("INSERT INTO dbo.orders VALUES (1);", app, transaction))
        {
            await order.ExecuteNonQueryAsync(Ct);
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var tagged = new NewJob("PlainJob", _payload, "default", uniqueKey: _key, tags: ["blue"], correlationId: "order-7");
        var create = store.CreateJobInTransactionAsync(tagged, transaction, "client", cancel.Token);
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(blocker.ServerProcessId)).Count > 0, $"the create waits to write {blockedTable}");
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => create).Should().ThrowAsync<OperationCanceledException>();
        await blocking.RollbackAsync(Ct);
        if (xactAbort)
        {
            await FluentActions.Awaiting(() => transaction.CommitAsync(Ct)).Should().ThrowAsync<Exception>("SQL Server rolled the transaction back");
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.orders")).Should().Be(0);
        }
        else
        {
            await using (var order = new SqlCommand("INSERT INTO dbo.orders VALUES (2);", app, transaction))
            {
                await order.ExecuteNonQueryAsync(Ct);
            }

            await transaction.CommitAsync(Ct);
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.orders")).Should().Be(2, "the application's transaction stayed usable");
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(0, "no part of the cancelled create was committed");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.job_transitions")).Should().Be(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.job_index")).Should().Be(0);
        (await store.CreateJobAsync(Plain(_key), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created, "the cancelled job holds no key");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ADuplicateCreateInAnOpenTransaction_DoesNotLockTheHolder_SoAWorkerCanClaimIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var worker = db.CreateStore(applicationName: "worker");
        var enqueued = (await store.CreateJobAsync(Plain(_key), "client", Ct)).JobId;
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);

        (await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct))
            .Should().BeEquivalentTo(new JobCreation(enqueued, JobCreationOutcome.Duplicate));

        var claimed = await worker.ClaimJobAsync(Claim(), Ct).WaitAsync(_noWait, Ct);
        claimed!.Job.Id.Should().Be(enqueued, "a worker claims the holder while the application's transaction is open");
        await transaction.CommitAsync(Ct);
    }
}
