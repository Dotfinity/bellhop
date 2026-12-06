using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>
/// Concurrency keys on real worker nodes on PostgreSQL, each node on a store of its own as separate processes would be:
/// the two-worker mutex scenario, a key's Max held while handlers succeed, fail, time out and lose their leases, and a slot freed
/// by lease recovery after its node stopped without ending its run. The nodes' clocks are fakes the test moves; the
/// store judges by database time.
/// </summary>
public sealed class ThrottleNodeTests(PostgresServer server)
{
    private const string _key = "tenant:7";

    private static readonly EnqueueOptions _keyed = new() { ConcurrencyKey = _key, Timeout = TimeSpan.FromDays(30) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int?> Maxes => new((int?)null, 2);

    [Fact]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "TECH-37")]
    public async Task Scn106_TwoFreeWorkersOnTwoNodes_RunTheJobsOfAMutexKeyOneAtATime()
    {
        await using var nodes = await Nodes.StartAsync(server, concurrency: 2);
        var throttles = nodes.All[0].Host.Services.GetRequiredService<IThrottleManager>();
        (await throttles.SetConcurrencyKeyMaxAsync(_key, 1, Ct)).Should().BeTrue();
        var j1 = (await nodes.All[0].Client.EnqueueAsync(new HeldKeyJob(1), _keyed, Ct)).JobId;
        var j2 = (await nodes.All[1].Client.EnqueueAsync(new HeldKeyJob(2), _keyed, Ct)).JobId;

        await nodes.RunUntilAsync(() => Task.FromResult(nodes.Runs.Running == 1), "one node claimed a job of tenant:7");
        var first = nodes.Runs.Started.Single();
        var claimsBefore = nodes.All.Select(n => n.Store.ClaimCalls).ToList();
        await nodes.RunUntilAsync(
            () => Task.FromResult(nodes.All.Select((n, i) => n.Store.ClaimCalls >= claimsBefore[i] + 3).All(more => more)),
            "both nodes, each with a free worker, tried more claims");

        var second = first == j1 ? j2 : j1;
        var waiting = await nodes.JobAsync(second);
        (waiting.State, waiting.Attempt, waiting.RetryAt).Should().Be((JobState.Enqueued, 0, (DateTimeOffset?)null), "the second job is never claimed while the first processes");
        nodes.Runs.Started.Should().ContainSingle();

        nodes.Runs.Release.Release();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(first)).State == JobState.Succeeded && nodes.Runs.Running == 1, "the first ended and the second was claimed");
        nodes.Runs.Release.Release();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(second)).State == JobState.Succeeded, "the second ended");

        nodes.Runs.MostAtOnce.Should().Be(1);
        (await nodes.JobAsync(second)).Attempt.Should().Be(1, "waiting for the key counted no attempt");
    }

    [Theory]
    [MemberData(nameof(Maxes))]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task TwoNodesRunningJobsWithOneKey_WhileHandlersSucceedFailTimeOutAndLoseLeases_NeverClaimAboveTheMax(int? max)
    {
        await using var nodes = await Nodes.StartAsync(server, concurrency: 4);
        await ThrottleAudit.InstallAsync(nodes.Db);
        await nodes.All[0].Host.Services.GetRequiredService<IThrottleManager>().SetConcurrencyKeyMaxAsync(_key, max, Ct);
        var options = new EnqueueOptions { ConcurrencyKey = _key, Timeout = TimeSpan.FromSeconds(5), MaxAttempts = 4, RetryDelays = [TimeSpan.Zero] };
        for (var i = 0; i < 40; i++)
        {
            await nodes.All[i % 2].Client.EnqueueAsync(new ChaoticKeyJob(i), options, Ct);
        }

        // The runs hold their slots until a claim has seen the key at its Max, and the clocks stand still so no run times
        // out meanwhile: a slot claims again as soon as its claim took a job, so the nodes reach the Max however slowly a
        // loaded server claims. Left to chance, a run often ends before the next claim of the key commits.
        await Polling.UntilAsync(
            () => nodes.Db.ScalarAsync<bool>($"SELECT coalesce(max(holders), 0) >= {max ?? 1} FROM audit.key_claims"),
            "a claim saw the key at its Max");
        nodes.Runs.LetRunsGoOn();

        var lostLeases = 0;
        var random = new Random(max ?? 1);
        await nodes.RunUntilAsync(
            async () =>
            {
                if (random.Next(4) == 0)
                {
                    lostLeases += await nodes.Db.ScalarAsync<int>(
                        $"""
                        WITH lost AS (
                            UPDATE bellhop.jobs SET lease_expires_at = now() - interval '1 second'
                            WHERE id = (SELECT id FROM bellhop.jobs WHERE state = {(int)JobState.Processing} ORDER BY random() LIMIT 1)
                            RETURNING id)
                        SELECT count(*)::int FROM lost
                        """);
                }

                return await nodes.Db.ScalarAsync<long>(
                    $"SELECT count(*) FROM bellhop.jobs WHERE state NOT IN ({(int)JobState.Succeeded}, {(int)JobState.DeadLettered})") == 0;
            },
            "every job succeeded or was dead-lettered",
            TimeSpan.FromSeconds(90));

        var claims = await ThrottleAudit.KeyClaimsAsync(nodes.Db);
        claims.Where(c => c.Holders > c.Max).Should().BeEmpty("no claim on either node makes more jobs with the key processing than its Max");
        claims.Max(c => c.Holders).Should().Be(max ?? 1);
        claims.Count.Should().BeGreaterThan(40, "retries, timeouts and recovered leases were claimed again");
        var history = await nodes.TransitionsAsync();
        history.Where(t => t.Reason == JobTransitionReason.Claimed).Select(t => t.Node).Distinct().Should().HaveCount(2, "both nodes claimed");
        history.Select(t => t.Reason).Should().Contain([JobTransitionReason.Failed, JobTransitionReason.Timeout, JobTransitionReason.Succeeded]);
        lostLeases.Should().BePositive();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{claims.Count} claims, {lostLeases} leases cut short, {history.Count(t => t.Reason == JobTransitionReason.Interrupted)} recovered, most handlers at once {nodes.Runs.MostAtOnce}");
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "TECH-37")]
    public async Task ANodeThatStopsWhileHoldingAKeySlot_HoldsItUntilItsLeaseIsRecovered_ThenTheOtherNodeClaimsTheNextJobWithTheKey()
    {
        await using var nodes = await Nodes.StartAsync(server, concurrency: 1, workers: 1);
        var crashed = nodes.All[0];
        var j1 = (await crashed.Client.EnqueueAsync(new HeldKeyJob(1), _keyed, Ct)).JobId;
        await nodes.RunUntilAsync(() => Task.FromResult(nodes.Runs.Running == 1), "the first node claimed j1");
        var j2 = (await crashed.Client.EnqueueAsync(new HeldKeyJob(2), _keyed, Ct)).JobId;

        // From here the first node's clock never moves again, so it renews no lease and runs no duty, as if its process
        // had died with j1's claim; its one worker slot stays busy.
        var survivor = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(() => Task.FromResult(survivor.Store.ClaimCalls >= 3), "the second node tried claims", only: survivor);
        (await nodes.JobAsync(j2)).State.Should().Be(JobState.Enqueued, "j1 still holds the key though its node is gone");
        await survivor.RunRecoveryAsync();
        (await nodes.JobAsync(j2)).State.Should().Be(JobState.Enqueued, "j1's lease has not run out, so it still holds the key");

        await nodes.Db.MoveBackAsync(j1, "lease_expires_at", 120);
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(j2)).State == JobState.Processing, "lease recovery freed the key and the second node claimed j2", only: survivor);

        var claimed = await nodes.JobAsync(j2);
        (claimed.LeaseOwner, claimed.Attempt).Should().Be((survivor.Id, 1));
        var recovered = await nodes.JobAsync(j1);
        (recovered.State, recovered.Attempt).Should().Be((JobState.Enqueued, 1), "j1 waits for the key again, behind j2");
        (await nodes.HistoryAsync(j1)).Should().Contain(t => t.Reason == JobTransitionReason.Interrupted && t.Node == survivor.Id);
        nodes.Runs.Release.Release(2);
    }

    /// <summary>
    /// Worker nodes on stores of their own over one test database, which register the throttle test jobs and share one
    /// <see cref="KeyedRuns"/>, and a reader on a store of its own.
    /// </summary>
    private sealed class Nodes : IAsyncDisposable
    {
        private readonly List<JobNode> _nodes = [];
        private readonly List<PostgreSqlJobStore> _stores = [];
        private readonly int _concurrency;
        private readonly DateTimeOffset _now;

        private Nodes(TestDatabase db, PostgreSqlJobStore reader, int concurrency, DateTimeOffset now)
        {
            Db = db;
            Reader = reader;
            _concurrency = concurrency;
            _now = now;
        }

        public TestDatabase Db { get; }

        public PostgreSqlJobStore Reader { get; }

        public KeyedRuns Runs { get; } = new();

        public IReadOnlyList<JobNode> All => _nodes;

        public static async Task<Nodes> StartAsync(PostgresServer server, int concurrency, int workers = 2)
        {
            var db = await server.CreateDatabaseAsync();
            var nodes = new Nodes(db, await db.CreateMigratedStoreAsync(), concurrency, await db.NowAsync());
            for (var i = 0; i < workers; i++)
            {
                await nodes.StartWorkerAsync();
            }

            return nodes;
        }

        public async Task<JobNode> StartWorkerAsync()
        {
            var store = Db.CreateStore();
            _stores.Add(store);
            // No recurring job: a test waits for every row to end, and an hourly occurrence is in a queue no worker drains.
            var node = await JobNode.StartAsync(store, worker: true, configure: Jobs, clock: _now, attributedJob: false);
            _nodes.Add(node);
            return node;
        }

        /// <summary>
        /// Moves the clock of every node, or only of <paramref name="only"/>, on by its PollInterval, on a thread of its
        /// own since the node's due work runs on the thread that moves its clock, until the condition holds.
        /// </summary>
        public Task RunUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null, JobNode? only = null) =>
            Polling.UntilAsync(
                async () =>
                {
                    foreach (var node in only is null ? _nodes : [only])
                    {
                        await Task.Run(() => node.Clock.Advance(node.PollInterval), Ct);
                    }

                    return await condition();
                },
                what,
                timeout);

        public async Task<JobInfo> JobAsync(JobId id) => (await Reader.GetJobAsync(id, Ct))!;

        public async Task<IReadOnlyList<JobTransition>> HistoryAsync(JobId id) => (await Reader.GetJobHistoryAsync(id, Ct))!;

        /// <summary>Every transition of every job the database holds.</summary>
        public async Task<IReadOnlyList<JobTransition>> TransitionsAsync()
        {
            var all = new List<JobTransition>();
            foreach (var job in await PostgresJobs.AllAsync(Db, Reader))
            {
                all.AddRange(await HistoryAsync(job.Id));
            }

            return all;
        }

        public async ValueTask DisposeAsync()
        {
            Runs.Release.Release(1000);
            foreach (var node in _nodes)
            {
                await node.DisposeAsync();
            }

            foreach (var store in _stores)
            {
                await store.DisposeAsync();
            }

            await Reader.DisposeAsync();
            await Db.DisposeAsync();
        }

        private void Jobs(BellhopBuilder bellhop)
        {
            bellhop.Services.AddSingleton(Runs);
            bellhop.AddJob<HeldKeyJob, HeldKeyJobHandler>().AddJob<ChaoticKeyJob, ChaoticKeyJobHandler>();
            bellhop.AddWorker(o => o.Concurrency = _concurrency);
        }
    }
}
