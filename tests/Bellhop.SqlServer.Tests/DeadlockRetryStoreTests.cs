using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.SqlServer.Tests;

/// <summary>
/// A call that runs again after losing the unique index counts the runs SQL Server chooses as deadlock victims apart:
/// they do not use up its attempts at the key, and, as for every other write, the last of the store's few deadlock retries
/// fails the call with the deadlock's own error rather than one saying the key kept changing. Every run is made a victim
/// here: a session of the test locks job_transitions, so the run waits to write its transition while it holds its job,
/// and the session then asks for the jobs table at a higher deadlock priority.
/// </summary>
public sealed class DeadlockRetryStoreTests(SqlServerServer server)
{
    // The store's deadlock retries: a call's fifth deadlock fails it.
    private const int MaxDeadlockAttempts = 5;

    // SQL Server's error for a deadlock's victim.
    private const int DeadlockVictim = 1205;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Calls => ["create", "bulk create", "requeue", "chain", "batch"];

    private static NewJob Plain() => new("PlainJob", "{}", "default");

    [Theory]
    [MemberData(nameof(Calls))]
    [Trait("Req", "TECH-44")]
    public async Task ACallMadeADeadlocksVictimOnEveryRun_FailsWithTheDeadlock_AfterTheDeadlockRetries(string call)
    {
        await using var db = await server.CreateDatabaseAsync();
        // One run's single command waits through a whole round, for the jobs table and then for job_transitions, which
        // on a machine busy with the rest of the gate can outlast the default 30 s command timeout and end the call early.
        await using var store = new SqlServerJobStore(
            new SqlConnectionStringBuilder(db.ConnectionString) { CommandTimeout = 120 }.ConnectionString,
            new SqlServerStoreOptions(),
            NullLoggerFactory.Instance);
        await store.MigrateAsync(Ct);
        var finished = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded} WHERE id = {long.Parse(finished.Value, CultureInfo.InvariantCulture)}");
        var jobsBefore = await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs");

        var holder = await db.OpenAsync();
        var holding = await HoldAsync(holder);
        await ExecuteAsync(holder, holding, LockTable("job_transitions"));
        var run = Call(store, call, finished);
        try
        {
            for (var round = 1; round <= MaxDeadlockAttempts; round++)
            {
                var waiting = round;
                var current = holder.ServerProcessId;
                await Polling.UntilAsync(
                    async () => (await db.BlockedByAsync(current)).Count > 0 || await RunEndedAsync(run, waiting),
                    $"run {round} waits to write its transition",
                    TimeSpan.FromSeconds(60));

                // The next session queues for job_transitions before this round's deadlock starts the next run, so it is
                // granted the table before that run whichever table the run asks for first.
                SqlConnection? next = null;
                SqlTransaction? nextTransaction = null;
                Task? locking = null;
                if (round < MaxDeadlockAttempts)
                {
                    next = await db.OpenAsync();
                    nextTransaction = await HoldAsync(next);
                    locking = ExecuteAsync(next, nextTransaction, LockTable("job_transitions"));
                    var queued = next.ServerProcessId;
                    // A session queued behind the run may be reported as blocked by the run rather than by the holder.
                    await Polling.UntilAsync(
                        async () => await db.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {queued} AND wait_type LIKE 'LCK[_]%'") > 0,
                        "the next session waits for job_transitions");
                }

                await ExecuteAsync(holder, holding, LockTable("jobs"));
                if (next is null)
                {
                    break;
                }

                await holding.RollbackAsync(Ct);
                await locking!;
                await holding.DisposeAsync();
                await holder.DisposeAsync();
                (holder, holding) = (next, nextTransaction!);
            }

            var failed = await FluentActions.Awaiting(() => run.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().ThrowAsync<SqlException>();
            failed.Which.Number.Should().Be(DeadlockVictim, "the last deadlock's error is the call's");
        }
        finally
        {
            await holding.DisposeAsync();
            await holder.DisposeAsync();
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(jobsBefore, "every run was rolled back");
        (await store.GetJobAsync(finished, Ct))!.State.Should().Be(JobState.Succeeded);
    }

    private static Task Call(SqlServerJobStore store, string call, JobId finished) => call switch
    {
        "create" => store.CreateJobAsync(Plain(), "client", Ct),
        "bulk create" => store.CreateJobsAsync([Plain(), Plain()], "client", Ct),
        "requeue" => store.RequeueJobAsync(finished, "admin", requiredState: null, Ct),
        "chain" => store.CreateChainAsync([Plain(), Plain()], "client", Ct),
        _ => store.CreateBatchAsync(new NewBatch("nightly", [Plain(), Plain()], []), "client", Ct),
    };

    // A run that ended before the test let it fail would never be blocked again: say how it ended instead of waiting.
    private static async Task<bool> RunEndedAsync(Task run, int round)
    {
        if (!run.IsCompleted)
        {
            return false;
        }

        try
        {
            await run;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"The call failed before round {round} could make it a deadlock's victim.", exception);
        }

        throw new InvalidOperationException($"The call succeeded before round {round} could make it a deadlock's victim.");
    }

    private static async Task<SqlTransaction> HoldAsync(SqlConnection connection)
    {
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, transaction, "SET DEADLOCK_PRIORITY HIGH;");
        return transaction;
    }

    private static string LockTable(string table) => $"SELECT COUNT(*) FROM bellhop.{table} WITH (TABLOCKX, HOLDLOCK);";

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync(Ct);
    }
}
