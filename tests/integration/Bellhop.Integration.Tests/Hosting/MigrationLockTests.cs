using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// Several nodes starting at once against one store whose schema is older than they expect. The store's migration
/// lock lives in MigrateAsync, so these run hosts over a shared schema with a real lock (<see cref="SharedSchema"/>),
/// which also checks that a node holding the lock is Starting until it has released it.
/// </summary>
public sealed class MigrationLockTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    public async Task ThreeNodesStartTogether_OnlyTheLockHolderMigrates_AndTheOthersWaitReReadAndApplyNothing()
    {
        using var schema = new SharedSchema(1, 3);
        // The first node to take the lock holds it until the other two are waiting for it.
        schema.BeforeApply = (_, version, ct) => version == 2
            ? Eventually.Async(() => schema.Waiting == 2, "the other nodes wait for the lock")
            : Task.CompletedTask;
        await using var cluster = Cluster.Create(schema, 3, worker: true);

        await cluster.StartAllAsync();

        var holder = schema.Applied[0].By;
        schema.Applied.Should().Equal([(2, holder), (3, holder)], "each migration is applied once, by the lock holder");
        schema.StoredVersion.Should().Be(3);
        schema.Violations.Should().BeEmpty();
        cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Running && n.Host.WorkerIsRunning());
        cluster.Nodes.Should().OnlyContain(n => n.Store.MigrateCalls == 1 && n.Store.SchemaReads >= 2, "every node called MigrateAsync and read the version again");
        var lockHolder = cluster.Nodes.Single(n => n.Store == holder);
        var waiters = cluster.Nodes.Where(n => n.Store != holder).ToList();
        cluster.Nodes.SelectMany(n => n.Logged("SchemaMigrated")).Select(l => l.Message).Should().Equal(
            ["Bellhop migrated the store's schema from version 1 to version 3: applied 2 (step 2), 3 (step 3)."],
            "only the node that applied the migrations logs a migration");
        lockHolder.Logged("SchemaFoundMigrated").Should().BeEmpty();
        waiters.Should().HaveCount(2).And.OnlyContain(n =>
            Equals(n.Logged("SchemaFoundMigrated").Single().Value("SchemaVersion"), 3) &&
            Equals(n.Logged("SchemaFoundMigrated").Single().Value("ReadVersion"), 1));
        cluster.Nodes.Should().OnlyContain(n => Equals(n.Logged("NodeRunning").Single().Value("SchemaVersion"), 3));
    }

    [Fact]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-24")]
    public async Task LockHolderFailsDuringItsMigration_AWaitingNodeTakesTheLock_AndAppliesOnlyWhatIsMissing()
    {
        using var schema = new SharedSchema(1, 3);
        IJobStore? failing = null;
        schema.BeforeApply = async (caller, version, ct) =>
        {
            if (version == 3 && Interlocked.CompareExchange(ref failing, caller, null) is null)
            {
                await Eventually.Async(() => schema.Waiting == 1, "the other node waits for the lock");
                throw new InvalidOperationException("The disk is full.");
            }
        };
        await using var cluster = Cluster.Create(schema, 2);

        var outcomes = await cluster.TryStartAllAsync();

        var failed = cluster.Nodes.Single(n => n.Store == failing);
        var other = cluster.Nodes.Single(n => n.Store != failing);
        outcomes[cluster.Nodes.IndexOf(failed)].Should().BeOfType<InvalidOperationException>()
            .Which.InnerException!.Message.Should().Be("The disk is full.");
        failed.Host.Node().State.Should().Be(NodeState.StartupFailed);
        other.Host.Node().State.Should().Be(NodeState.Running);
        schema.Applied.Should().Equal([(2, failed.Store), (3, other.Store)], "version 2 stays applied and is not applied again");
        other.Logged("SchemaMigrated").Single().Value("Migrations").Should().Be("applied 3 (step 3)");
        schema.Violations.Should().BeEmpty("the failing node released the lock while it was still Starting");
        schema.Holder.Should().BeNull();
    }

    [Theory]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-42")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartCancelledWhileHoldingOrWaitingForTheLock_TheNodeLeavesStarting_HavingReleasedIt(bool cancelTheHolder)
    {
        using var schema = new SharedSchema(1, 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        schema.BeforeApply = (caller, _, ct) => schema.Applied.Count == 0 && schema.Waiting == 0 && !release.Task.IsCompleted
            ? release.Task.WaitAsync(ct)
            : Task.CompletedTask;
        await using var cluster = Cluster.Create(schema, 2);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var second = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var holderStart = cluster.Nodes[0].Host.StartAsync(first.Token);
        await Eventually.Async(() => schema.Holder == cluster.Nodes[0].Store, "the first node holds the lock");
        var waiterStart = cluster.Nodes[1].Host.StartAsync(second.Token);
        await Eventually.Async(() => schema.Waiting == 1, "the second node waits for the lock");
        var (cancelled, survivor) = cancelTheHolder ? (0, 1) : (1, 0);
        await (cancelTheHolder ? first : second).CancelAsync();
        release.TrySetResult();
        var starts = new[] { holderStart, waiterStart };

        await FluentActions.Awaiting(() => starts[cancelled]).Should().ThrowAsync<OperationCanceledException>();
        await starts[survivor];

        cluster.Nodes[cancelled].Host.Node().State.Should().NotBe(NodeState.Running).And.NotBe(NodeState.Starting);
        cluster.Nodes[cancelled].Host.WorkerIsRunning().Should().BeFalse();
        cluster.Nodes[survivor].Host.Node().State.Should().Be(NodeState.Running);
        schema.Applied.Should().Equal([(2, cluster.Nodes[survivor].Store)], "the cancelled node applied nothing");
        schema.Violations.Should().BeEmpty();
        (schema.Holder, schema.Waiting).Should().Be((null, 0), "the lock is free and nobody waits");
    }

    [Fact]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-25")]
    public async Task HostStopsWhileANodeThatRetriedTheStoreWaitsForTheLock_TheNodeStops_WithoutHavingHeldIt()
    {
        using var schema = new SharedSchema(1, 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        schema.BeforeApply = (_, _, ct) => release.Task.WaitAsync(ct);
        await using var cluster = Cluster.Create(schema, 2);
        var (holder, retrying) = (cluster.Nodes[0], cluster.Nodes[1]);
        var holderStart = holder.Host.StartAsync(Ct);
        await Eventually.Async(() => schema.Holder == holder.Store, "the first node holds the lock");

        retrying.Store.SchemaFailure = new IOException("The database did not answer.");
        await retrying.Host.StartAsync(Ct);
        retrying.Store.SchemaFailure = null;
        await retrying.RunUntilAsync(() => schema.Waiting == 1, "the retrying node reached the store and waits for the lock", TimeSpan.FromSeconds(1));
        await retrying.Host.StopAsync(Ct);
        release.TrySetResult();
        await holderStart;

        retrying.Host.Node().State.Should().Be(NodeState.Stopped);
        retrying.Host.WorkerIsRunning().Should().BeFalse();
        holder.Host.Node().State.Should().Be(NodeState.Running);
        schema.Applied.Should().Equal([(2, holder.Store)]);
        schema.Violations.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "SCN-5")]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task AutoMigrateOff_NoNodeAppliesAMigration(int storedVersion, bool accepted)
    {
        using var schema = new SharedSchema(storedVersion, 3);
        await using var cluster = Cluster.Create(schema, 3, configure: b => b.Configure(o => o.AutoMigrate = false));

        var outcomes = await cluster.TryStartAllAsync();

        cluster.Nodes.Should().OnlyContain(n => n.Store.MigrateCalls == 0);
        schema.Applied.Should().BeEmpty();
        schema.StoredVersion.Should().Be(storedVersion);
        outcomes.Should().OnlyContain(o => (o == null) == accepted, accepted ? "one version older is accepted" : "two versions older is not");
        cluster.Nodes.Should().OnlyContain(n => (n.Host.Node().State == NodeState.Running) == accepted);
    }

    [Fact]
    [Trait("Req", "REQ-24")]
    [Trait("Req", "REQ-22")]
    public async Task NodesStartingOneAfterAnother_MigrateOnce_AndLeaveTheMigratedSchemaUnchanged()
    {
        using var schema = new SharedSchema(0, 3);
        await using var cluster = Cluster.Create(schema, 3);

        var versions = new List<int>();
        foreach (var node in cluster.Nodes)
        {
            await node.Host.StartAsync(Ct);
            versions.Add(schema.StoredVersion);
        }

        versions.Should().Equal(3, 3, 3);
        schema.Applied.Select(a => a.Version).Should().Equal(1, 2, 3);
        cluster.Nodes.Skip(1).Should().OnlyContain(n => n.Store.MigrateCalls == 0, "a node finds the schema current and has nothing to apply");
        cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Running);
    }

    [Fact]
    [Trait("Req", "REQ-24")]
    public Task Property_InMemoryStore_MigratingAnyNumberOfTimes_LeavesTheSchemaAsMigratingOnce() =>
        RandomCases.ForAllAsync(50, async random =>
        {
            IJobStore store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var once = await store.GetSchemaAsync(Ct);

            var applied = new List<SchemaMigration>();
            for (var i = random.Next(1, 6); i > 0; i--)
            {
                applied.AddRange(await store.MigrateAsync(Ct));
            }

            applied.Should().BeEmpty();
            (await store.GetSchemaAsync(Ct)).Should().Be(once);
        });

    [Fact]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-24")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    public Task Property_OverRandomStartsFailuresAndCancellations_OnlyTheLockHolderMigrates_AndItIsStartingWhileItHoldsTheLock() =>
        RandomCases.ForAllAsync(40, async random =>
        {
            var expected = random.Next(1, 5);
            var stored = random.Next(0, expected);
            var count = random.Next(2, 4);
            using var schema = new SharedSchema(stored, expected);
            var cancels = Enumerable.Range(0, count).Select(_ => CancellationTokenSource.CreateLinkedTokenSource(Ct)).ToList();
            var failAt = random.Chance() ? random.Next(stored + 1, expected + 1) : (int?)null;
            var cancelAt = random.Chance() ? random.Next(stored + 1, expected + 1) : (int?)null;
            var cancelled = random.Next(count);
            var yields = Enumerable.Range(0, 16).Select(_ => random.Next(3)).ToList();
            var failed = 0;
            await using var cluster = Cluster.Create(schema, count, workers: Enumerable.Range(0, count).Select(_ => random.Chance()).ToList());
            schema.BeforeApply = async (caller, version, ct) =>
            {
                for (var i = yields[version % yields.Count]; i > 0; i--)
                {
                    await Task.Yield();
                }

                if (version == cancelAt)
                {
                    await cancels[cancelled].CancelAsync();
                    ct.ThrowIfCancellationRequested();
                }

                if (version == failAt && Interlocked.Exchange(ref failed, 1) == 0)
                {
                    throw new InvalidOperationException("The migration failed.");
                }
            };

            try
            {
                var outcomes = await cluster.TryStartAllAsync(cancels);

                var context = $"schema {stored}/{expected}, {count} nodes, fail at {failAt}, cancel node {cancelled} at {cancelAt}";
                schema.Violations.Should().BeEmpty(context);
                schema.Applied.Select(a => a.Version).Should().Equal(Enumerable.Range(stored + 1, schema.StoredVersion - stored), "each version once, in order; " + context);
                (schema.Holder, schema.Waiting).Should().Be((null, 0), context);
                cluster.Nodes.Where(n => n.Logged("SchemaMigrated").Count > 0)
                    .Should().OnlyContain(n => schema.Applied.Any(a => a.By == n.Store), "a node that applied nothing logs no migration; " + context);
                for (var i = 0; i < count; i++)
                {
                    var state = cluster.Nodes[i].Host.Node().State;
                    state.Should().NotBe(NodeState.Starting, context);
                    if (state == NodeState.Running)
                    {
                        outcomes[i].Should().BeNull(context);
                        schema.StoredVersion.Should().Be(expected, "with AutoMigrate on a node runs only on the expected schema; " + context);
                        // A node that read the schema once it was migrated has nothing to migrate and logs neither.
                        var node = cluster.Nodes[i];
                        var logged = schema.Applied.Any(a => a.By == node.Store) ? (1, 0) : node.Store.MigrateCalls > 0 ? (0, 1) : (0, 0);
                        (node.Logged("SchemaMigrated").Count, node.Logged("SchemaFoundMigrated").Count)
                            .Should().Be(logged, "a running node that migrated logs it, one that found the schema migrated says so; " + context);
                    }
                    else
                    {
                        outcomes[i].Should().NotBeNull(context);
                    }
                }

                var undisturbed = failAt is null && cancelAt is null;
                if (undisturbed)
                {
                    cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Running, context);
                }
            }
            finally
            {
                cancels.ForEach(c => c.Dispose());
            }
        });

    /// <summary>Nodes over one in-memory store whose schema and migration lock they share, each with its own clock.</summary>
    private sealed class Cluster : IAsyncDisposable
    {
        private Cluster(List<JobNode> nodes) => Nodes = nodes;

        public List<JobNode> Nodes { get; }

        public static Cluster Create(
            SharedSchema schema,
            int count,
            bool worker = false,
            Action<BellhopBuilder>? configure = null,
            IReadOnlyList<bool>? workers = null)
        {
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var nodes = Enumerable.Range(0, count)
                .Select(i => JobNode.Create(
                    new ObservedStore(store) { SharedSchema = schema },
                    worker: workers?[i] ?? worker,
                    claims: false,
                    configure: configure))
                .ToList();
            schema.StateOf = caller => nodes.Single(n => n.Store == caller).Host.Node().State;
            return new Cluster(nodes);
        }

        public async Task StartAllAsync() => await Task.WhenAll(Nodes.Select(n => Task.Run(() => n.Host.StartAsync(Ct), Ct)));

        /// <summary>Starts every node at once, each with its own token when given; null for each start that completed.</summary>
        public async Task<Exception?[]> TryStartAllAsync(IReadOnlyList<CancellationTokenSource>? tokens = null) =>
            await Task.WhenAll(Nodes.Select((n, i) => Task.Run(async () =>
            {
                try
                {
                    await n.Host.StartAsync(tokens?[i].Token ?? Ct);
                    return null;
                }
                catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
                {
                    SecretScan.Scan(exception);
                    return (Exception?)exception;
                }
            })));

        public async ValueTask DisposeAsync()
        {
            foreach (var node in Nodes)
            {
                await node.DisposeAsync();
            }
        }
    }
}
