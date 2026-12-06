using System.Data;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// The PostgreSQL store creating a job inside the application's own transaction: the job, its history and its NOTIFY
/// exist only once the application commits; a transaction the store cannot write through is refused before anything is
/// written, and left usable; and a unique key taken in the transaction is held, but its existing holder is not locked.
/// </summary>
public sealed class TransactionalEnqueueStoreTests(PostgresServer server)
{
    private const string _payload = "{\"To\":\"ada\",\"Count\":1}";
    private const string _key = "order-7";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Plain(string? key = null, DuplicatePolicy policy = DuplicatePolicy.Ignore, TimeSpan? delay = null) =>
        new("PlainJob", _payload, "default", delay: delay, uniqueKey: key, duplicatePolicy: policy);

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], _lease);

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task AJobCreatedInTheTransaction_IsInvisible_AndUnclaimable_AndUnannounced_UntilTheApplicationCommits()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = db.CreateStore();
        await using var listener = await ChannelListener.StartAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var creation = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);

        creation.Outcome.Should().Be(JobCreationOutcome.Created);
        (await other.GetJobAsync(creation.JobId, Ct)).Should().BeNull("another session cannot see an uncommitted job");
        (await other.ClaimJobAsync(Claim(), Ct)).Should().BeNull("no worker claims a job whose transaction is open");
        (await listener.NotificationsSinceLastReadAsync()).Should().Be(0, "the NOTIFY waits for the commit");

        await transaction.CommitAsync(Ct);

        (await listener.NotificationsSinceLastReadAsync()).Should().Be(1, "the commit delivers the job's NOTIFY");
        var job = (await other.GetJobAsync(creation.JobId, Ct))!;
        (job.State, job.Name, job.Queue, job.Payload).Should().Be((JobState.Enqueued, "PlainJob", "default", _payload));
        (await other.GetJobHistoryAsync(creation.JobId, Ct))!.Select(t => (t.From, t.To, t.Reason, t.Node))
            .Should().Equal((null, JobState.Enqueued, JobTransitionReason.Created, "client"));
        (await other.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(creation.JobId, "a worker claims it once it is committed");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "SCN-113")]
    [Trait("Req", "TECH-37")]
    public async Task AJobCreatedInATransactionThatRollsBack_LeavesNoJob_NoHistory_NoNotification_AndNothingToClaim()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var listener = await ChannelListener.StartAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        var creation = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);

        await transaction.RollbackAsync(Ct);

        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(0);
        (await listener.NotificationsSinceLastReadAsync()).Should().Be(0, "a rolled-back NOTIFY is never delivered");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData("delay")]
    [InlineData("time")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task AScheduledJobCreatedInTheTransaction_IsStoredScheduled_OnceItCommits_WithoutANotification(string form)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var listener = await ChannelListener.StartAsync(db);
        var at = (await db.NowAsync()).AddDays(1);
        var job = form == "delay" ? Plain(delay: TimeSpan.FromDays(1)) : new NewJob("PlainJob", _payload, "default", scheduledAt: at);
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var creation = await store.CreateJobInTransactionAsync(job, transaction, "client", Ct);
        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull();
        await transaction.CommitAsync(Ct);

        var stored = (await store.GetJobAsync(creation.JobId, Ct))!;
        stored.State.Should().Be(JobState.Scheduled);
        stored.ScheduledAt.Should().BeCloseTo(at, TimeSpan.FromMinutes(1));
        (await listener.NotificationsSinceLastReadAsync()).Should().Be(0, "a job scheduled for later makes no work available");
    }

    [Theory]
    [InlineData("deferred constraint")]
    [InlineData("session ended")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ACommitThatFails_LeavesNoJob_AndNoNotification(string failure)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(
            """
            CREATE TABLE customers (id int PRIMARY KEY);
            CREATE TABLE orders (id int PRIMARY KEY, customer_id int NOT NULL REFERENCES customers DEFERRABLE INITIALLY DEFERRED);
            """);
        await using var listener = await ChannelListener.StartAsync(db);
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        await using (var order = new NpgsqlCommand("INSERT INTO orders VALUES (1, 99)", app, transaction))
        {
            await order.ExecuteNonQueryAsync(Ct);
        }

        var creation = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);
        if (failure == "session ended")
        {
            await db.TerminateAsync(app.ProcessID);
        }

        var commit = () => transaction.CommitAsync(Ct);

        if (failure == "deferred constraint")
        {
            (await commit.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }
        else
        {
            await commit.Should().ThrowAsync<NpgsqlException>();
        }

        (await store.GetJobAsync(creation.JobId, Ct)).Should().BeNull();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        (await listener.NotificationsSinceLastReadAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ATransactionOfAnotherProvider_IsRefused_AndNothingIsWritten()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        using var transaction = new ForeignTransaction();

        var refused = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The transaction is a Bellhop.Storage.Conformance.Checks.ForeignTransaction, but the PostgreSQL store writes only through an NpgsqlTransaction*nothing was written*");

        refused.Which.ParamName.Should().Be("transaction");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ATransactionOnAnotherDatabase_IsRefused_NothingIsWrittenToEither_AndTheTransactionStaysUsable(bool migrated)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var elsewhere = await server.CreateDatabaseAsync();
        if (migrated)
        {
            await using var otherStore = await elsewhere.CreateMigratedStoreAsync();
        }

        await elsewhere.ExecuteAsync("CREATE TABLE orders (id int PRIMARY KEY)");
        await using var app = await elsewhere.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var refused = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The transaction is on a connection to a different database than the PostgreSQL store's*nothing was written*");

        refused.Which.ParamName.Should().Be("transaction");
        await using (var order = new NpgsqlCommand("INSERT INTO orders VALUES (1)", app, transaction))
        {
            (await order.ExecuteNonQueryAsync(Ct)).Should().Be(1, "the refusal leaves the application's transaction usable");
        }

        await transaction.CommitAsync(Ct);
        (await elsewhere.ScalarAsync<long>("SELECT count(*) FROM orders")).Should().Be(1);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        if (migrated)
        {
            (await elsewhere.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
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
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        var transaction = await app.BeginTransactionAsync(Ct);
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
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        await transaction.DisposeAsync();
    }

    [Fact]
    [Trait("Req", "INV-101")]
    public async Task ATransactionAnEarlierErrorAborted_FailsWithTheServersError_AndNothingIsWritten()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        await using (var broken = new NpgsqlCommand("SELECT 1 / 0", app, transaction))
        {
            await FluentActions.Awaiting(() => broken.ExecuteScalarAsync(Ct)).Should().ThrowAsync<PostgresException>();
        }

        (await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct))
            .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InFailedSqlTransaction);

        await transaction.RollbackAsync(Ct);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Theory]
    [InlineData("null job")]
    [InlineData("null transaction")]
    [InlineData("invalid node")]
    [InlineData("cancelled")]
    [Trait("Req", "INV-101")]
    public async Task InvalidArguments_AreRejected_BeforeTheTransactionIsUsed(string fault)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var call = () => store.CreateJobInTransactionAsync(
            fault == "null job" ? null! : Plain(),
            fault == "null transaction" ? null! : transaction,
            fault == "invalid node" ? "" : "client",
            fault == "cancelled" ? cancelled.Token : Ct);

        if (fault == "cancelled")
        {
            await call.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            (await call.Should().ThrowAsync<ArgumentException>()).Which.ParamName
                .Should().Be(fault switch { "null job" => "job", "null transaction" => "transaction", _ => "node" });
        }

        await using (var usable = new NpgsqlCommand("SELECT 1", app, transaction))
        {
            (await usable.ExecuteScalarAsync(Ct)).Should().Be(1, "the transaction is left as it was");
        }

        await transaction.CommitAsync(Ct);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ASecondCreateOfTheKeyInTheSameTransaction_FindsTheFirstAsItsHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var first = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);
        var second = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);
        await transaction.CommitAsync(Ct);

        (first.Outcome, second.Outcome, second.JobId).Should().Be((JobCreationOutcome.Created, JobCreationOutcome.Duplicate, first.JobId));
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ACreateOfTheKeyOutsideWaitsForTheTransaction_AndFindsTheKeyHeldAfterACommit_OrFreeAfterARollback(bool commit)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var outsider = db.CreateStore();
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        var inside = await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct);

        var outside = Task.Run(() => outsider.CreateJobAsync(Plain(_key), "other", Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the outside create waits on the key the transaction took");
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

        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ReplaceScheduleInTheTransaction_MovesTheCommittedHolder_OnlyOnceItCommits()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, _key);
        var before = (await store.GetJobAsync(holder, Ct))!.ScheduledAt!.Value;
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var creation = await store.CreateJobInTransactionAsync(Plain(_key, DuplicatePolicy.ReplaceSchedule, TimeSpan.FromDays(3)), transaction, "client", Ct);

        creation.Should().BeEquivalentTo(new JobCreation(holder, JobCreationOutcome.Rescheduled));
        (await store.GetJobAsync(holder, Ct))!.ScheduledAt.Should().Be(before, "another session sees the move only once it commits");
        await transaction.CommitAsync(Ct);
        (await store.GetJobAsync(holder, Ct))!.ScheduledAt.Should().BeCloseTo(before.AddDays(2), TimeSpan.FromMinutes(1));
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ADuplicateCreateInAnOpenTransaction_DoesNotLockTheHolder_SoAWorkerCanClaimIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var worker = db.CreateStore();
        var enqueued = await PostgresJobs.InStateAsync(db, store, JobState.Enqueued, _key);
        var scheduled = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, "scheduled-key");
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        (await store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct))
            .Should().BeEquivalentTo(new JobCreation(enqueued, JobCreationOutcome.Duplicate));
        (await store.CreateJobInTransactionAsync(Plain("scheduled-key", DuplicatePolicy.ReplaceSchedule, TimeSpan.FromDays(2)), transaction, "client", Ct))
            .Outcome.Should().Be(JobCreationOutcome.Rescheduled);

        (await LockedAsync(db, enqueued)).Should().BeFalse("a duplicate read the holder without a row lock");
        (await LockedAsync(db, scheduled)).Should().BeTrue("moving a holder's time does lock it, which shows the check sees a lock");
        var claimed = await worker.ClaimJobAsync(new JobClaim("node-a", [(await store.GetJobAsync(enqueued, Ct))!.Queue], ["PlainJob"], _lease), Ct);
        claimed!.Job.Id.Should().Be(enqueued, "a worker claims the holder while the application's transaction is open");
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task UnderRepeatableRead_AKeyTakenAfterTheSnapshot_FailsWithASerializationError()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(IsolationLevel.RepeatableRead, Ct);
        await using (var snapshot = new NpgsqlCommand("SELECT count(*) FROM bellhop.jobs", app, transaction))
        {
            await snapshot.ExecuteScalarAsync(Ct);
        }

        var taken = await store.CreateJobAsync(Plain(_key), "other", Ct);

        (await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct))
            .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);

        await transaction.RollbackAsync(Ct);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
        (await store.GetJobAsync(taken.JobId, Ct))!.UniqueKey.Should().Be(_key);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ReplaceScheduleInTheTransaction_LeavesAHolderAnotherSessionMovedOutOfScheduled_AndAnswersDuplicate()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled, _key);
        var scheduledAt = (await store.GetJobAsync(holder, Ct))!.ScheduledAt;
        await using var promoter = await db.OpenAsync();
        await using var promotion = await promoter.BeginTransactionAsync(Ct);
        await using (var promote = new NpgsqlCommand(
            FormattableString.Invariant(
                $"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued}, enqueued_at = now(), enqueue_order = nextval('bellhop.enqueue_order') WHERE id = {PostgresJobs.Number(holder)}"),
            promoter,
            promotion))
        {
            (await promote.ExecuteNonQueryAsync(Ct)).Should().Be(1, "another session promotes the holder, uncommitted");
        }

        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        var create = Task.Run(
            () => store.CreateJobInTransactionAsync(Plain(_key, DuplicatePolicy.ReplaceSchedule, TimeSpan.FromDays(3)), transaction, "client", Ct), Ct);
        await WaitForALockAsync(db, "the move waits on the holder the promotion holds");
        await promotion.CommitAsync(Ct);

        var creation = await create;
        await transaction.CommitAsync(Ct);

        creation.Should().BeEquivalentTo(new JobCreation(holder, JobCreationOutcome.Duplicate), "the holder left Scheduled before the move could land");
        var stored = (await store.GetJobAsync(holder, Ct))!;
        (stored.State, stored.ScheduledAt).Should().Be((JobState.Enqueued, scheduledAt));
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-44")]
    public async Task ACreateInTheTransaction_WaitsForAnotherTransactionHoldingTheKey_AndFindsItHeldAfterItCommits_OrFreeAfterItRollsBack(bool commit)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var otherApp = await db.OpenAsync();
        await using var other = await otherApp.BeginTransactionAsync(Ct);
        var first = await store.CreateJobInTransactionAsync(Plain(_key), other, "other", Ct);
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var create = Task.Run(() => store.CreateJobInTransactionAsync(Plain(_key), transaction, "client", Ct), Ct);
        await WaitForALockAsync(db, "the create waits on the key the other transaction took");
        if (commit)
        {
            await other.CommitAsync(Ct);
        }
        else
        {
            await other.RollbackAsync(Ct);
        }

        var creation = await create;
        await transaction.CommitAsync(Ct);

        if (commit)
        {
            creation.Should().BeEquivalentTo(new JobCreation(first.JobId, JobCreationOutcome.Duplicate));
        }
        else
        {
            creation.Outcome.Should().Be(JobCreationOutcome.Created);
            creation.JobId.Should().NotBe(first.JobId);
        }

        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
        (await store.GetJobAsync(creation.JobId, Ct))!.UniqueKey.Should().Be(_key);
    }

    [Theory]
    [InlineData("TimeSpan.MaxValue", true)]
    [InlineData("TimeSpan.MinValue", true)]
    [InlineData("a day past the latest time", true)]
    [InlineData("a day before the latest time", false)]
    [InlineData("a day past the earliest time", true)]
    [InlineData("a day after the earliest time", false)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ADelayBeyondTheRepresentableTimes_IsRefused_WritesNothing_AndLeavesTheTransactionUsable(string delay, bool outOfRange)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var now = await db.NowAsync();
        var value = delay switch
        {
            "TimeSpan.MaxValue" => TimeSpan.MaxValue,
            "TimeSpan.MinValue" => TimeSpan.MinValue,
            "a day past the latest time" => DateTimeOffset.MaxValue - now + TimeSpan.FromDays(1),
            "a day before the latest time" => DateTimeOffset.MaxValue - now - TimeSpan.FromDays(1),
            "a day past the earliest time" => DateTimeOffset.MinValue - now - TimeSpan.FromDays(1),
            _ => DateTimeOffset.MinValue - now + TimeSpan.FromDays(1),
        };
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var call = () => store.CreateJobInTransactionAsync(Plain(delay: value), transaction, "client", Ct);

        if (outOfRange)
        {
            (await call.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("job");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        }
        else
        {
            (await call()).Outcome.Should().Be(JobCreationOutcome.Created);
        }

        (await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct)).Outcome
            .Should().Be(JobCreationOutcome.Created, "the refusal left the application's transaction usable");
        await transaction.CommitAsync(Ct);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(outOfRange ? 1 : 2);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task AJobCreatedLateInALongTransaction_TakesTheStatementsTime_NotTheTransactionsStart()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var app = await db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        DateTimeOffset started;
        await using (var start = new NpgsqlCommand("SELECT now()", app, transaction))
        await using (var reader = await start.ExecuteReaderAsync(Ct))
        {
            (await reader.ReadAsync(Ct)).Should().BeTrue();
            started = await reader.GetFieldValueAsync<DateTimeOffset>(0, Ct);
        }

        await using (var sleep = new NpgsqlCommand("SELECT pg_sleep(1)", app, transaction))
        {
            await sleep.ExecuteNonQueryAsync(Ct);
        }

        var delay = TimeSpan.FromHours(1);
        var scheduled = await store.CreateJobInTransactionAsync(Plain(delay: delay), transaction, "client", Ct);
        var enqueued = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);
        await transaction.CommitAsync(Ct);

        var job = (await store.GetJobAsync(scheduled.JobId, Ct))!;
        job.CreatedAt.Should().BeOnOrAfter(started.AddSeconds(0.9), "the job takes the statement's time, a second after the transaction began");
        (job.ScheduledAt - job.CreatedAt).Should().Be(delay);
        (await store.GetJobHistoryAsync(scheduled.JobId, Ct))!.Single().At.Should().Be(job.CreatedAt);
        var enqueuedJob = (await store.GetJobAsync(enqueued.JobId, Ct))!;
        enqueuedJob.CreatedAt.Should().BeOnOrAfter(started.AddSeconds(0.9));
        (await db.ScalarAsync<DateTimeOffset>($"SELECT enqueued_at FROM bellhop.jobs WHERE id = {PostgresJobs.Number(enqueued.JobId)}"))
            .Should().Be(enqueuedJob.CreatedAt);
    }

    [Theory]
    [InlineData("connection string")]
    [InlineData("SET TIME ZONE")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-37")]
    public async Task ATransactionOnTheStoresDatabase_IsAccepted_WhateverTheSessionsTimeZone(string how)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var connectionString = how == "connection string"
            ? new NpgsqlConnectionStringBuilder(db.ConnectionString) { Timezone = "Pacific/Chatham" }.ConnectionString
            : db.ConnectionString;
        await using var app = new NpgsqlConnection(connectionString);
        await app.OpenAsync(Ct);
        if (how == "SET TIME ZONE")
        {
            await using var zone = new NpgsqlCommand("SET TIME ZONE 'Pacific/Chatham'", app);
            await zone.ExecuteNonQueryAsync(Ct);
        }

        await using var transaction = await app.BeginTransactionAsync(Ct);
        await using (var check = new NpgsqlCommand("SHOW TimeZone", app, transaction))
        {
            (await check.ExecuteScalarAsync(Ct)).Should().Be("Pacific/Chatham", "the session's time zone differs from the store's");
        }

        var creation = await store.CreateJobInTransactionAsync(Plain(), transaction, "client", Ct);
        await transaction.CommitAsync(Ct);

        creation.Outcome.Should().Be(JobCreationOutcome.Created);
        (await store.GetJobAsync(creation.JobId, Ct)).Should().NotBeNull();
    }

    private static Task WaitForALockAsync(TestDatabase db, string what) =>
        Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            what);

    // Whether another session's NOWAIT lock of the job's row fails because a transaction holds it.
    private static async Task<bool> LockedAsync(TestDatabase db, JobId id)
    {
        await using var session = await db.OpenAsync();
        await using var transaction = await session.BeginTransactionAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT id FROM bellhop.jobs WHERE id = $1 FOR UPDATE NOWAIT", session, transaction);
        command.Parameters.AddWithValue(long.Parse(id.Value, CultureInfo.InvariantCulture));
        try
        {
            await command.ExecuteScalarAsync(Ct);
            return false;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return true;
        }
    }
}
