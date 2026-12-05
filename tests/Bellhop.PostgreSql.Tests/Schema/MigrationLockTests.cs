using Bellhop.Hosting;
using Bellhop.PostgreSql.Schema;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// Nodes migrating one PostgreSQL schema at the same time, serialised by the store's advisory lock. A migration is held
/// part-way by <see cref="MigrationBlocker"/>, so the lock can be watched in pg_locks while it is held.
/// </summary>
public sealed class MigrationLockTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long Key => AdvisoryLockKey.Migration("bellhop");

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-22")]
    public async Task SeveralNodesStartTogether_OneHoldsTheAdvisoryLock_TheOthersWait_ThenReReadAndApplyNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 4, worker: true);
        await using var blocker = await MigrationBlocker.StartAsync(db);

        var starts = Enumerable.Range(0, 4).Select(i => cluster.TryStartAsync(i)).ToList();
        var holder = await blocker.WaitForBlockedSessionAsync();
        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 4, "every node holds or waits for the lock");
        var sessions = await db.AdvisoryLockSessionsAsync(Key);
        cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Starting, "no node runs while the schema is migrated");
        await blocker.DisposeAsync();
        var outcomes = await Task.WhenAll(starts);

        sessions.Where(s => s.Granted).Should().ContainSingle("at most one node holds the lock").Which.Pid.Should().Be(holder);
        sessions.Where(s => !s.Granted).Should().HaveCount(3, "the other nodes wait for it");
        outcomes.Should().OnlyContain(o => o == null);
        cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Running && n.Host.WorkerIsRunning());
        var migrated = cluster.Nodes.SelectMany(n => n.Logged("SchemaMigrated")).Should().ContainSingle("each migration ran once, on the lock holder").Subject;
        migrated.Message.Should().StartWith($"Bellhop migrated the store's schema from version 0 to version {EmbeddedMigrations.ExpectedVersion}: applied 1 (");
        cluster.Nodes.SelectMany(n => n.Logged("SchemaFoundMigrated")).Select(l => l.Message).Should().Equal(
            Enumerable.Repeat(
                $"Bellhop found the store's schema already migrated to version {EmbeddedMigrations.ExpectedVersion}, by another " +
                "node or a migration script, since this node read version 0; this node applied nothing.",
                3),
            "the others read the version again under the lock and found it migrated");
        Enumerable.Range(0, 4).Select(i => cluster.StoreLogged(i, "MigrationLockWaiting").Count).Should().BeEquivalentTo([0, 1, 1, 1]);
        var waiting = Enumerable.Range(0, 4).SelectMany(i => cluster.StoreLogged(i, "MigrationLockWaiting")).First();
        (waiting.EventId.Id, waiting.Level, waiting.Value("Schema")).Should().Be((4000, LogLevel.Information, "bellhop"));
        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 0, "no session holds or waits for the lock");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-24")]
    public Task Property_StoresMigratingAtTheSameMoment_ApplyEachMigrationOnce() =>
        RandomCases.ForAllAsync(5, async random =>
        {
            await using var db = await server.CreateDatabaseAsync();
            var stores = Enumerable.Range(0, random.Next(2, 7)).Select(_ => db.CreateStore()).ToList();
            try
            {
                var results = await Task.WhenAll(stores.Select(s => Task.Run(() => s.MigrateAsync(Ct), Ct)));

                results.SelectMany(r => r).Select(m => m.Version).Should().Equal(EmbeddedMigrations.All.Select(m => m.Version));
                results.Where(r => r.Count > 0).Should().ContainSingle();
                (await stores[0].GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
            }
            finally
            {
                foreach (var store in stores)
                {
                    await store.DisposeAsync();
                }
            }
        });

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-24")]
    public async Task LockHolderKilledWhileItMigrates_PostgreSqlReleasesTheLock_AndAWaitingNodeCompletesTheMigration()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using (var store = reference.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 2);
        await using var blocker = await MigrationBlocker.StartAsync(db);
        var killed = cluster.TryStartAsync(0);
        var holder = await blocker.WaitForBlockedSessionAsync();
        var waiter = cluster.TryStartAsync(1);
        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 2, "the second node waits for the lock");

        await db.TerminateAsync(holder);
        await Polling.UntilAsync(
            async () => await db.AdvisoryLockSessionsAsync(Key) is [{ Granted: true } only] && only.Pid != holder,
            "the waiting node takes the lock");
        await blocker.DisposeAsync();

        (await killed).Should().BeOfType<InvalidOperationException>("the node whose session ended fails its start");
        (await waiter).Should().BeNull();
        cluster.StateOf(0).Should().Be(NodeState.StartupFailed);
        cluster.StateOf(1).Should().Be(NodeState.Running);
        cluster.Nodes[1].Logged("SchemaMigrated").Single().Message.Should().Contain("applied 1 (", "the waiting node read version 0 again and migrated");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty();
        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 0, "no node stays waiting");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-42")]
    public async Task LockHolderStartCancelledWhileItMigrates_ItLeavesStartingHavingReleasedTheLock_AndTheWaiterMigrates()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 2);
        await using var blocker = await MigrationBlocker.StartAsync(db);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = cluster.TryStartAsync(0, cancel.Token);
        var holder = await blocker.WaitForBlockedSessionAsync();
        var waiter = cluster.TryStartAsync(1);
        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 2, "the second node waits for the lock");

        await cancel.CancelAsync();
        var outcome = await cancelled;
        await Polling.UntilAsync(
            async () => await db.AdvisoryLockSessionsAsync(Key) is [{ Granted: true } only] && only.Pid != holder,
            "the cancelled node's session has ended and the waiting node holds the lock");
        await blocker.DisposeAsync();

        outcome.Should().BeAssignableTo<OperationCanceledException>();
        cluster.StateOf(0).Should().NotBe(NodeState.Starting).And.NotBe(NodeState.Running);
        (await waiter).Should().BeNull();
        cluster.StateOf(1).Should().Be(NodeState.Running);
        (await cluster.Nodes[1].Store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    public async Task WaitForTheLockCancelled_Throws_AndLeavesNoSessionWaiting()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var holder = await db.OpenAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({Key})", holder))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        await using var store = db.CreateStore();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var migrate = store.MigrateAsync(cancel.Token);
        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 2, "the store waits for the lock");

        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => migrate).Should().ThrowAsync<OperationCanceledException>();
        await Polling.UntilAsync(
            async () => await db.AdvisoryLockSessionsAsync(Key) is [{ Granted: true } only] && only.Pid == holder.ProcessID,
            "only the holder is left");
        (await db.SnapshotAsync()).Should().BeEmpty("the cancelled store applied nothing");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    public async Task SuccessfulMigration_ReleasesTheLock()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = db.CreateStore();

        await store.MigrateAsync(Ct);

        await Polling.UntilAsync(async () => (await db.AdvisoryLockSessionsAsync(Key)).Count == 0, "the migration's session has ended");
        await using var other = db.CreateStore();
        (await other.MigrateAsync(Ct)).Should().BeEmpty("another store takes the lock at once and finds nothing to apply");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task SchemasInOneDatabase_HaveLocksOfTheirOwn_SoOneMigratesWhileTheOtherIsLocked()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var holder = await db.OpenAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({Key})", holder))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        await using var store = db.CreateStore("orders_jobs");

        var applied = await store.MigrateAsync(Ct);

        applied.Should().NotBeEmpty("the lock of \"bellhop\" does not hold up \"orders_jobs\"");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public void MigrationLockKey_IsFixedForASchemaName_AndDiffersBetweenSchemas()
    {
        // Nodes of different releases share the lock only while the key stays the same.
        AdvisoryLockKey.Migration("bellhop").Should().Be(-6_233_222_551_221_885_229, "the 64-bit FNV-1a hash of \"bellhop:migration:bellhop\"");
        AdvisoryLockKey.Migration("orders_jobs").Should().NotBe(AdvisoryLockKey.Migration("bellhop"));
        AdvisoryLockKey.Migration("bellhop").Should().NotBe(AdvisoryLockKey.Controls("bellhop")).And.NotBe(AdvisoryLockKey.ConcurrencyLimits("bellhop"));
    }
}
