using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Jobs enqueued through the client inside the application's own transaction, on the database the store uses, while
/// worker nodes on stores of their own claim: a worker runs a job exactly when its transaction committed.
/// </summary>
public sealed class TransactionalEnqueueNodeTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "TECH-37")]
    public async Task AJobEnqueuedInAnOpenTransaction_IsNotClaimed_UntilTheTransactionCommits_AndThenAWorkerRunsIt()
    {
        await using var nodes = await Nodes.StartAsync(server, workers: 1);
        await using var app = await nodes.Db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);

        var id = (await nodes.Client.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Transaction = transaction }, Ct)).JobId;
        await nodes.RunClaimPassesAsync();

        nodes.Claimed.Should().BeEmpty("no worker claims a job whose transaction is open");
        (await nodes.Reader.GetJobAsync(id, Ct)).Should().BeNull();

        await transaction.CommitAsync(Ct);
        await nodes.RunUntilCompletedAsync(1);

        nodes.Claimed.Select(c => c.Job).Should().Equal(id);
        (await nodes.Reader.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "SCN-113")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "TECH-37")]
    public async Task Scn113_AJobEnqueuedInATransactionThatRollsBack_IsNeverClaimed_WhileTheWorkerRunsTheJobsAfterIt()
    {
        await using var nodes = await Nodes.StartAsync(server, workers: 1);
        await using var app = await nodes.Db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        var rolledBack = (await nodes.Client.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Transaction = transaction }, Ct)).JobId;

        await transaction.RollbackAsync(Ct);
        await nodes.RunClaimPassesAsync();
        var after = (await nodes.Client.Client.EnqueueAsync(new PlainJob("bob", 2), ct: Ct)).JobId;
        await nodes.RunUntilCompletedAsync(1);

        nodes.Claimed.Select(c => c.Job).Should().Equal([after], "the worker claims the job enqueued after, and never the rolled-back one");
        (await nodes.Reader.GetJobAsync(rolledBack, Ct)).Should().BeNull();
        (await nodes.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "SCN-113")]
    [Trait("Req", "TECH-37")]
    public async Task WithTwoWorkersClaiming_OverManyTransactionsThatCommitOrRollBackAtRandom_ExactlyTheCommittedJobsAreClaimed_EachOnce()
    {
        const int Transactions = 160;
        const int Lanes = 4;
        var random = new Random(113);
        var commits = Enumerable.Range(0, Transactions).Select(_ => random.Chance()).ToArray();
        await using var nodes = await Nodes.StartAsync(server, workers: 2);
        var committed = new ConcurrentBag<JobId>();
        var rolledBack = new ConcurrentBag<JobId>();

        await Task.WhenAll(Enumerable.Range(0, Lanes).Select(lane => Task.Run(
            async () =>
            {
                await using var app = await nodes.Db.OpenAsync();
                for (var i = lane; i < Transactions; i += Lanes)
                {
                    await using var transaction = await app.BeginTransactionAsync(Ct);
                    var id = (await nodes.Client.Client.EnqueueAsync(new PlainJob($"t{i}", i), new EnqueueOptions { Transaction = transaction }, Ct)).JobId;
                    if (commits[i])
                    {
                        await transaction.CommitAsync(Ct);
                        committed.Add(id);
                    }
                    else
                    {
                        await transaction.RollbackAsync(Ct);
                        rolledBack.Add(id);
                    }
                }
            },
            Ct)));
        await nodes.RunUntilCompletedAsync(committed.Count);
        await nodes.RunClaimPassesAsync();

        committed.Should().NotBeEmpty();
        rolledBack.Should().NotBeEmpty("the seed rolls some transactions back");
        nodes.Claimed.Select(c => c.Job).Should().BeEquivalentTo(committed, "every committed job is claimed, once, and nothing else is");
        nodes.Claimed.Select(c => c.Job).Should().NotIntersectWith(rolledBack);
        (await nodes.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(committed.Count, "a rolled-back job is never stored");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "TECH-37")]
    public async Task ADelayBeyondTheEarliestTime_InATransaction_IsThrownToTheCaller_AsARejection_AndLeavesTheTransactionUsable()
    {
        await using var nodes = await Nodes.StartAsync(server, workers: 0);
        await using var app = await nodes.Db.OpenAsync();
        await using var transaction = await app.BeginTransactionAsync(Ct);
        var inTransaction = new EnqueueOptions { Transaction = transaction };

        await FluentActions.Awaiting(() => nodes.Client.Client.ScheduleAsync(new PlainJob("ada", 1), TimeSpan.MinValue, inTransaction, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();

        nodes.Client.Logged("JobCreationFailed").Should().BeEmpty("the store refused the time before writing anything");
        var id = (await nodes.Client.Client.EnqueueAsync(new PlainJob("bob", 2), inTransaction, Ct)).JobId;
        await transaction.CommitAsync(Ct);
        (await nodes.Reader.GetJobAsync(id, Ct)).Should().NotBeNull();
        (await nodes.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
    }

    /// <summary>
    /// A client node, and worker nodes each on a store of their own, on one database; the workers record what they
    /// claim and complete, and a further store reads what they wrote.
    /// </summary>
    /// <remarks>
    /// The nodes declare no recurring job: the tests count every row of bellhop.jobs, and a worker would add one for the
    /// hourly job when the store's clock passes the hour during a test.
    /// </remarks>
    private sealed class Nodes : IAsyncDisposable
    {
        private readonly List<PostgreSqlJobStore> _stores = [];
        private readonly List<JobNode> _workers = [];
        private readonly ConcurrentQueue<JobId> _completed = new();

        private Nodes(TestDatabase db, PostgreSqlJobStore reader)
        {
            Db = db;
            Reader = reader;
            _stores.Add(reader);
        }

        public TestDatabase Db { get; }

        public PostgreSqlJobStore Reader { get; }

        public JobNode Client { get; private set; } = null!;

        /// <summary>Every job a worker claimed, with the node that claimed it, in order.</summary>
        public ConcurrentQueue<(string Node, JobId Job)> Claimed { get; } = new();

        public static async Task<Nodes> StartAsync(PostgresServer server, int workers)
        {
            var db = await server.CreateDatabaseAsync();
            var nodes = new Nodes(db, await db.CreateMigratedStoreAsync());
            var now = await db.NowAsync();
            for (var i = 0; i < workers; i++)
            {
                var store = nodes.NewStore();
                var observed = new ObservedStore(store);
                observed.OnClaim = claimed =>
                {
                    if (claimed is not null)
                    {
                        nodes.Claimed.Enqueue((claimed.Job.LeaseOwner!, claimed.Job.Id));
                    }
                };
                observed.OnCompleted = (id, marked) =>
                {
                    if (marked)
                    {
                        nodes._completed.Enqueue(id);
                    }
                };
                nodes._workers.Add(await JobNode.StartAsync(observed, worker: true, client: false, clock: now, attributedJob: false));
            }

            nodes.Client = await JobNode.StartAsync(nodes.NewStore(), clock: now, attributedJob: false);
            return nodes;
        }

        /// <summary>Moves each worker's clock on until two more of its claims have answered.</summary>
        public Task RunClaimPassesAsync()
        {
            var before = _workers.Select(w => w.Store.ClaimsAnsweredBy(w.Id)).ToList();
            return Eventually.Async(
                () => _workers.Select((w, i) => w.Store.ClaimsAnsweredBy(w.Id) >= before[i] + 2).All(done => done),
                "every worker claimed twice more",
                AdvanceWorkers);
        }

        /// <summary>Moves the workers' clocks on until they have completed <paramref name="count"/> jobs.</summary>
        public Task RunUntilCompletedAsync(int count) =>
            Eventually.Async(() => _completed.Count >= count, $"the workers completed {count} jobs", AdvanceWorkers, TimeSpan.FromSeconds(60));

        public async ValueTask DisposeAsync()
        {
            foreach (var worker in _workers)
            {
                await worker.DisposeAsync();
            }

            if (Client is not null)
            {
                await Client.DisposeAsync();
            }

            foreach (var store in _stores)
            {
                await store.DisposeAsync();
            }

            await Db.DisposeAsync();
        }

        private PostgreSqlJobStore NewStore()
        {
            var store = Db.CreateStore();
            _stores.Add(store);
            return store;
        }

        private void AdvanceWorkers()
        {
            foreach (var worker in _workers)
            {
                worker.Clock.Advance(worker.PollInterval);
            }
        }
    }
}
