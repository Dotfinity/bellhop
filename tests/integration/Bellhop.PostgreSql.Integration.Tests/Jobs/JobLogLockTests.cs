using Bellhop.PostgreSql.Storage;
using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// An append to a job's log locks the job's row only against other writers of the row: while one is held part way, after
/// it locked the row, another session can still insert a row that references the job, such as a transition, and only a
/// lock for update of the row waits. Each check on a database of its own.
/// </summary>
public sealed class JobLogLockTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public async Task WhileAnAppendHoldsTheJobsRow_AnotherSessionInsertsARowReferencingTheJob_WithoutWaiting()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var (s, db) = (new ConformanceContinuationStore(postgres), postgres.Db);
        var (id, run) = await s.ProcessingAsync();
        var number = PostgresJobs.Number(id);

        // The append's second statement reads the log's lines, so it waits here once its first has locked the job's row.
        await using var blocker = await db.OpenAsync();
        await using var blocking = await blocker.BeginTransactionAsync(Ct);
        await ExecuteAsync(blocker, blocking, "LOCK TABLE bellhop.job_log_lines IN ACCESS EXCLUSIVE MODE");
        var append = Task.Run(
            () => s.Store.AppendJobLogAsync(id, run.LeaseToken, new JobLogAppend { Lines = [JobLogStoreChecks.Line("held")], Limit = 4096 }, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND pid <> pg_backend_pid()") == 1,
            "the append waits for the log's lines, its job row locked");

        await using var other = await db.OpenAsync();
        await using (var updating = await other.BeginTransactionAsync(Ct))
        {
            var refused = await FluentActions.Awaiting(() => ExecuteAsync(other, updating, $"SELECT id FROM bellhop.jobs WHERE id = {number} FOR UPDATE NOWAIT"))
                .Should().ThrowAsync<PostgresException>();
            refused.Which.SqlState.Should().Be("55P03", "the append holds a lock on the job's row");
        }

        await using (var inserting = await other.BeginTransactionAsync(Ct))
        {
            await ExecuteAsync(other, inserting, "SET LOCAL lock_timeout = '5s'");
            await ExecuteAsync(
                other,
                inserting,
                $"INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason) VALUES ({number}, 1, 1, now(), 'bystander', 0)");
            await inserting.CommitAsync(Ct);
        }

        append.IsCompleted.Should().BeFalse("the append is still held, its row lock with it, while the insert went through");
        await blocking.CommitAsync(Ct);
        (await append.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await s.Store.GetJobLogAsync(id, Ct))!.Lines.Select(l => l.Message).Should().Equal(["held"]);
        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id = {number} AND node = 'bystander'")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-31")]
    public void Inspection_AnAppendLocksTheJobsRowForNoKeyUpdate()
    {
        var sql = new StoreSql("bellhop");

        sql.LockHeldJob.Should().Contain("FOR NO KEY UPDATE", "no key of the job changes, so rows that reference it are not blocked");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
