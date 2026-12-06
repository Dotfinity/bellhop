using System.Globalization;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// A call that runs again after losing the unique index counts the runs SQL Server chooses as deadlock victims apart:
/// they do not use up its attempts at the key, and, as for every other write, the last of the store's few deadlock retries
/// fails the call with the deadlock's own error rather than one saying the key kept changing. Every run is made a victim
/// here: a session of the test holds shared key-range locks over job_transitions, so the run waits to write its transition
/// while it holds its job, and the session then asks for the jobs rows at a higher deadlock priority.
/// </summary>
/// <remarks>
/// Only key locks are used. SQL Server partitions table locks on a machine with 16 or more schedulers: a TABLOCKX queued
/// behind another waits on partition 0 alone, so it reserves nothing on the partition where the run's intent lock waits,
/// and a run retried as the holder let go could take that partition first and finish. Shared range locks are compatible
/// with each other, so the next round's session joins the current one's before it lets go, and the run never finds
/// job_transitions free.
/// </remarks>
public sealed class DeadlockRetryStoreTests(SqlServerServer server)
{
    // The store's deadlock retries: a call's fifth deadlock fails it.
    private const int _maxDeadlockAttempts = 5;

    // SQL Server's error for a deadlock's victim.
    private const int _deadlockVictim = 1205;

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
        await ExecuteAsync(holder, holding, _holdTransitionInserts);
        var run = Call(store, call, finished);
        try
        {
            for (var round = 1; round <= _maxDeadlockAttempts; round++)
            {
                var waiting = round;
                var current = holder.ServerProcessId;
                await Polling.UntilAsync(
                    async () => (await db.BlockedByAsync(current)).Count > 0 || await RunEndedAsync(run, waiting),
                    $"run {round} waits to write its transition",
                    TimeSpan.FromSeconds(60));

                // The next session asks for the same shared range locks now. It queues behind the run's insert, and is
                // granted them the moment the deadlock below removes that insert, before the next run starts.
                SqlConnection? next = null;
                SqlTransaction? nextTransaction = null;
                Task? joining = null;
                if (round < _maxDeadlockAttempts)
                {
                    next = await db.OpenAsync();
                    nextTransaction = await HoldAsync(next);
                    joining = ExecuteAsync(next, nextTransaction, _holdTransitionInserts);
                    var queued = next.ServerProcessId;
                    await Polling.UntilAsync(
                        async () => await db.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {queued} AND wait_type LIKE 'LCK[_]%'") > 0,
                        "the next session waits behind the run's insert");
                }

                await ExecuteAsync(holder, holding, _holdTheEndOfJobs);
                await ExecuteAsync(holder, holding, _holdJobs);
                if (next is null)
                {
                    break;
                }

                await joining!;
                await holding.RollbackAsync(Ct);
                await holding.DisposeAsync();
                await holder.DisposeAsync();
                (holder, holding) = (next, nextTransaction!);
            }

            var failed = await FluentActions.Awaiting(() => run.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().ThrowAsync<SqlException>();
            failed.Which.Number.Should().Be(_deadlockVictim, "the last deadlock's error is the call's");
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

    // Shared range locks over every key of job_transitions' clustered index, the end of the range included: any insert waits
    // for them, and sessions that hold them do not wait for each other.
    private const string _holdTransitionInserts = "SELECT COUNT(*) FROM bellhop.job_transitions WITH (HOLDLOCK, ROWLOCK, INDEX(1));";

    // The range past the newest job, the run's own included (read without a lock), so no job can be added after it. Taken
    // before HoldJobs waits on the run's job: once the deadlock lets that scan go on, the run's next try could otherwise add
    // its job past the scan's end before the scan locks it, and be made a victim twice in one round.
    private const string _holdTheEndOfJobs =
        "SELECT COUNT(*) FROM bellhop.jobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK, INDEX(1)) WHERE id > (SELECT MAX(id) FROM bellhop.jobs WITH (NOLOCK));";

    // Update and range locks over every key of jobs: waits for the run's written job, and once granted keeps the run's next
    // try from writing one.
    private const string _holdJobs = "SELECT COUNT(*) FROM bellhop.jobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK, INDEX(1));";

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync(Ct);
    }
}
