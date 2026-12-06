using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Bulk enqueue through the client on PostgreSQL: unique keys under each policy, a statement failed part way or cut
/// off, all or none over random calls with random faults, and workers on two nodes claiming while bulk calls land.
/// </summary>
public sealed class BulkEnqueueTests(PostgresServer server)
{
    private const string _key = "order-42";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Fault
    {
        None,
        RowFails,
        FailsBeforeWriting,
        AnswerLostAfterWriting,
    }

    private static PlainJob[] Jobs(string call, int count) => [.. Enumerable.Range(0, count).Select(i => new PlainJob(call, i))];

    private static Task<long> StoredOfAsync(TestDatabase db, string call) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE payload::json->>'To' = '{call}'");

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    public async Task ABulkCallWithAKeyHeldUnderError_StoresNone_AndUnderIgnore_AnswersTheHolderAndStoresTheRest()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Processing, _key);
        EnqueueOptions? Keyed(PlainJob job, DuplicatePolicy policy) => job.Count == 1 ? new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = policy } : null;

        var refused = (await FluentActions.Awaiting(() => node.Client.EnqueueManyAsync(Jobs("refused", 3), job => Keyed(job, DuplicatePolicy.Error), Ct))
            .Should().ThrowAsync<DuplicateJobException>()).Which;
        var ignored = await node.Client.EnqueueManyAsync(Jobs("ignored", 3), job => Keyed(job, DuplicatePolicy.Ignore), Ct);

        (refused.JobName, refused.UniqueKey, refused.ExistingJobId).Should().Be(("PlainJob", _key, holder));
        (await StoredOfAsync(db, "refused")).Should().Be(0, "a held key under Error stores none of the call");
        ignored[1].Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        (ignored[0].WasDuplicate, ignored[2].WasDuplicate).Should().Be((false, false));
        (await StoredOfAsync(db, "ignored")).Should().Be(2, "the rest of the call is stored");
        (await store.GetJobAsync(holder, Ct))!.State.Should().Be(JobState.Processing, "the holder is left as it was");
        node.Logged("DuplicateJobRejected").Should().ContainSingle();
        node.Logged("JobsCreationFailed").Should().BeEmpty("a refusal is not a store failure");
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task AFaultAfterSomeRowsWereWritten_FailsTheCall_StoresNoneOfIt_AndTheClientLogsTheFailure()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        await RowFault.InstallAsync(db);
        await RowFault.FailAtAsync(db, 6);

        var failed = (await FluentActions.Awaiting(() => node.Client.EnqueueManyAsync(Jobs("faulted", 10), ct: Ct))
            .Should().ThrowAsync<PostgresException>()).Which;

        failed.SqlState.Should().Be(RowFault.SqlState);
        (await RowFault.RowsReachedAsync(db)).Should().Be(6, "five rows were written before the sixth failed");
        (await StoredOfAsync(db, "faulted")).Should().Be(0);
        var entry = node.Logged("JobsCreationFailed").Should().ContainSingle().Which;
        (entry.EventId.Id, entry.Level, entry.Value("Count"), entry.Exception).Should().Be((2200, LogLevel.Error, (object?)10, (Exception?)failed));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task AConnectionCutBeforeTheStatementEnds_FailsTheCall_StoresNoneOfIt_AndTheClientLogsTheFailure()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        await RowFault.InstallAsync(db);
        await using var session = await db.OpenAsync();
        await using var inserting = await session.BeginTransactionAsync(Ct);
        await PostgresJobs.InsertActiveHolderAsync(session, inserting, _key);

        var enqueue = Task.Run(() => node.Client.EnqueueManyAsync(Jobs("cut", 6), job => job.Count == 5 ? new EnqueueOptions { UniqueKey = _key } : null, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'transactionid'") == 1,
            "the bulk statement waits on the key index, its rows written");
        (await RowFault.RowsReachedAsync(db)).Should().Be(7, "the holder's row and all six of the call's");
        await db.TerminateAsync(await db.ScalarAsync<int>("SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"));

        var failed = (await FluentActions.Awaiting(() => enqueue).Should().ThrowAsync<NpgsqlException>()).Which;
        await inserting.RollbackAsync(Ct);
        (await StoredOfAsync(db, "cut")).Should().Be(0, "the statement was never committed, so none of the rows it wrote are kept");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        var entry = node.Logged("JobsCreationFailed").Should().ContainSingle().Which;
        (entry.EventId.Id, entry.Value("Count"), entry.Exception).Should().Be((2200, (object?)6, (Exception?)failed));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task EveryCallsJobs_AreAllStoredOrNone_AndEveryCallThatReturned_HasAllOfThemStored()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        await RowFault.InstallAsync(db);

        await RandomCases.ForAllAsync(12, async random =>
        {
            var seed = random.Next();
            for (var n = 0; n < 5; n++)
            {
                var call = FormattableString.Invariant($"call-{seed}-{n}");
                var size = random.Next(1, 31);
                var fault = random.Pick(Enum.GetValues<Fault>());
                var what = $"{call}: {size} jobs, {fault}";
                await RowFault.FailAtAsync(db, fault == Fault.RowFails ? random.Next(1, size + 1) : null);
                node.Store.BulkCreateFailure = fault == Fault.FailsBeforeWriting ? new NpgsqlException("connection reset") : null;
                node.Store.BulkCreateAnswerLost = fault == Fault.AnswerLostAfterWriting ? new TimeoutException("the answer was lost") : null;

                IReadOnlyList<EnqueueResult>? results = null;
                try
                {
                    results = await node.Client.EnqueueManyAsync(Jobs(call, size), ct: Ct);
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                }

                var stored = await StoredOfAsync(db, call);
                stored.Should().BeOneOf([0L, size], $"{what}: a call's jobs are all stored or none");
                if (results is not null)
                {
                    stored.Should().Be(size, $"{what}: the call returned, so all of its jobs are stored");
                }

                stored.Should().Be(fault is Fault.None or Fault.AnswerLostAfterWriting ? size : 0, what);
                (results is not null).Should().Be(fault == Fault.None, what);
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    public async Task WorkersOnTwoNodesClaimingWhileBulkCallsLand_AndAReaderPollingTheTable_NeverSeePartOfACall()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        var checks = new BulkCallChecks(db);
        void Register(BellhopBuilder bellhop) => bellhop.AddJob<BulkCallJob, BulkCallJobHandler>().Services.AddSingleton(checks);
        await using var clientStore = await db.CreateMigratedStoreAsync();
        await using var storeA = await db.CreateMigratedStoreAsync();
        await using var storeB = await db.CreateMigratedStoreAsync();
        // No recurring job: the reader groups every row by its call, and an hourly occurrence would have none.
        await using var client = await JobNode.StartAsync(clientStore, clock: now, configure: Register, attributedJob: false);
        await using var workerA = await JobNode.StartAsync(storeA, worker: true, clock: now, configure: Register, attributedJob: false);
        await using var workerB = await JobNode.StartAsync(storeB, worker: true, clock: now, configure: Register, attributedJob: false);
        JobNode[] workers = [workerA, workerB];
        var random = new Random(7);
        var sizes = Enumerable.Range(0, 40).Select(_ => random.Next(2, 41)).ToArray();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var partial = new ConcurrentQueue<string>();
        var reads = 0;
        var reader = Task.Run(
            async () =>
            {
                await using var connection = await db.OpenAsync();
                while (!stop.IsCancellationRequested)
                {
                    await using var command = new NpgsqlCommand("SELECT (payload::json->>'Call')::int, count(*) FROM bellhop.jobs GROUP BY 1", connection);
                    await using var rows = await command.ExecuteReaderAsync(CancellationToken.None);
                    while (await rows.ReadAsync(CancellationToken.None))
                    {
                        var (call, count) = (rows.GetInt32(0), rows.GetInt64(1));
                        if (count != sizes[call])
                        {
                            partial.Enqueue(FormattableString.Invariant($"call {call}: {count} of {sizes[call]} jobs"));
                        }
                    }

                    reads++;
                }
            },
            CancellationToken.None);
        var pacing = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    foreach (var worker in workers)
                    {
                        worker.Clock.Advance(worker.PollInterval);
                    }

                    await Task.Delay(5, CancellationToken.None);
                }
            },
            CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, 2).Select(lane => Task.Run(
            async () =>
            {
                for (var call = lane; call < sizes.Length; call += 2)
                {
                    var current = call;
                    await client.Client.EnqueueManyAsync(Enumerable.Range(0, sizes[current]).Select(i => new BulkCallJob(current, i)), ct: Ct);
                }
            },
            Ct)));
        var total = sizes.Sum();
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(FormattableString.Invariant($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Succeeded}")) == total,
            "the workers ran every job",
            TimeSpan.FromMinutes(2));
        await stop.CancelAsync();
        await Task.WhenAll(reader, pacing);

        partial.Should().BeEmpty("no reader sees part of a call's jobs, whatever their state");
        reads.Should().BeGreaterThan(10, "the reader polled while the calls landed");
        checks.Seen.Should().HaveCount(total);
        checks.Seen.Should().OnlyContain(seen => seen.Visible == sizes[seen.Call], "a worker that claimed one job of a call finds all of it stored");
        workers.Select(w => w.Logged("JobClaimed").Count).Sum().Should().Be(total);
    }

    /// <summary>What the workers saw: for each job they ran, how many jobs of its call the table held at that moment.</summary>
    public sealed class BulkCallChecks(TestDatabase db)
    {
        public ConcurrentQueue<(int Call, long Visible)> Seen { get; } = new();

        public async Task SeeAsync(int call, CancellationToken ct)
        {
            await using var connection = await db.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT count(*) FROM bellhop.jobs WHERE (payload::json->>'Call')::int = $1", connection);
            command.Parameters.AddWithValue(call);
            Seen.Enqueue((call, (long)(await command.ExecuteScalarAsync(ct))!));
        }
    }

    public sealed record BulkCallJob(int Call, int Index) : IJob;

    public sealed class BulkCallJobHandler(BulkCallChecks checks) : IJobHandler<BulkCallJob>
    {
        public Task HandleAsync(BulkCallJob job, JobContext ctx, CancellationToken ct) => checks.SeeAsync(job.Call, ct);
    }
}
