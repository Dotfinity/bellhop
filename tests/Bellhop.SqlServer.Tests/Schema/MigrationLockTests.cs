using System.Data;
using Bellhop.Hosting;
using Bellhop.SqlServer.Schema;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// Nodes migrating one SQL Server schema at the same time, serialised by the store's session-owned application lock
/// (sp_getapplock). A migration is held part-way by <see cref="MigrationBlocker"/>, so the lock can be watched in
/// sys.dm_tran_locks while it is held.
/// </summary>
public sealed class MigrationLockTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Resource => AppLockResource.Migration("bellhop");

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-22")]
    public async Task SeveralNodesStartTogether_OneHoldsTheAppLock_TheOthersWait_ThenReReadAndApplyNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 4, worker: true);

        var (starts, blocker, holder, migrating) = await StartBehindTheBlockerAsync(db, cluster);
        await using var disposing = blocker;
        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 4, "one node holds the lock and the others wait for it");
        var sessions = await db.AppLockSessionsAsync(Resource);
        cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Starting, "no node runs while the schema is migrated");
        await blocker.DisposeAsync();
        var outcomes = await Task.WhenAll(starts);

        sessions.Where(s => s.Granted).Should().ContainSingle("at most one node holds the lock").Which.Session.Should().Be(holder);
        sessions.Where(s => !s.Granted).Should().HaveCount(3, "the other nodes wait for it");
        outcomes.Should().OnlyContain(o => o == null);
        cluster.Nodes.Should().OnlyContain(n => n.Host.Node().State == NodeState.Running && n.Host.WorkerIsRunning());
        var migrated = cluster.Nodes.SelectMany(n => n.Logged("SchemaMigrated")).Should().ContainSingle("each migration ran once, on the lock holder").Subject;
        migrated.Message.Should().StartWith($"Bellhop migrated the store's schema from version 0 to version {EmbeddedMigrations.ExpectedVersion}: applied 1 (");
        cluster.Nodes[migrating].Logged("SchemaMigrated").Should().ContainSingle();
        cluster.Nodes.SelectMany(n => n.Logged("SchemaFoundMigrated")).Select(l => l.Message).Should().Equal(
            Enumerable.Repeat(
                $"Bellhop found the store's schema already migrated to version {EmbeddedMigrations.ExpectedVersion}, by another " +
                "node or a migration script, since this node read version 0; this node applied nothing.",
                3),
            "the others read the version again under the lock and found it migrated");
        Enumerable.Range(0, 4).Select(i => cluster.StoreLogged(i, "SqlServerMigrationLockWaiting").Count).Should().Equal([1, 1, 1, 1], "each found the lock held when it began");
        var waiting = cluster.StoreLogged(0, "SqlServerMigrationLockWaiting")[0];
        (waiting.EventId.Id, waiting.Level, waiting.Value("Schema")).Should().Be((4100, LogLevel.Information, "bellhop"));
        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 0, "no session holds or waits for the lock");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-24")]
    public Task Property_StoresMigratingAtTheSameMoment_ApplyEachMigrationOnce() =>
        RandomCases.ForAllAsync(3, async random =>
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
    public async Task LockHolderKilledWhileItMigrates_SqlServerReleasesTheLock_AndAWaitingNodeCompletesTheMigration()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using (var store = reference.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 2);
        var (starts, blocker, holder, killed) = await StartBehindTheBlockerAsync(db, cluster);
        await using var disposing = blocker;
        var waiting = 1 - killed;
        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 2, "the other node waits for the lock");

        await db.KillAsync(holder);
        await Polling.UntilAsync(
            async () => await db.AppLockSessionsAsync(Resource) is [{ Granted: true } only] && only.Session != holder,
            "the waiting node takes the lock");
        await blocker.DisposeAsync();

        (await starts[killed]).Should().BeOfType<InvalidOperationException>("the node whose session ended fails its start");
        (await starts[waiting]).Should().BeNull();
        cluster.StateOf(killed).Should().Be(NodeState.StartupFailed);
        cluster.StateOf(waiting).Should().Be(NodeState.Running);
        cluster.Nodes[waiting].Logged("SchemaMigrated").Single().Message.Should().Contain("applied 1 (", "the waiting node read version 0 again and migrated");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty();
        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 0, "no node stays waiting");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-42")]
    public async Task LockHolderStartCancelledWhileItMigrates_ItLeavesStartingHavingReleasedTheLock_AndTheWaiterMigrates()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 2);
        CancellationTokenSource[] cancels = [CancellationTokenSource.CreateLinkedTokenSource(Ct), CancellationTokenSource.CreateLinkedTokenSource(Ct)];
        try
        {
            var (starts, blocker, holder, cancelled) = await StartBehindTheBlockerAsync(db, cluster, [.. cancels.Select(c => c.Token)]);
            await using var disposing = blocker;
            var waiting = 1 - cancelled;
            await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 2, "the other node waits for the lock");

            await cancels[cancelled].CancelAsync();
            var outcome = await starts[cancelled];
            await Polling.UntilAsync(
                async () => await db.AppLockSessionsAsync(Resource) is [{ Granted: true } only] && only.Session != holder,
                "the cancelled node's session has ended and the waiting node holds the lock");
            await blocker.DisposeAsync();

            outcome.Should().BeAssignableTo<OperationCanceledException>();
            cluster.StateOf(cancelled).Should().NotBe(NodeState.Starting).And.NotBe(NodeState.Running);
            (await starts[waiting]).Should().BeNull();
            cluster.StateOf(waiting).Should().Be(NodeState.Running);
            (await cluster.Nodes[waiting].Store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        }
        finally
        {
            Array.ForEach(cancels, c => c.Dispose());
        }
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    public async Task WaitForTheLockCancelled_Throws_AndLeavesNoSessionWaiting()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var holder = await HoldLockAsync(db, Resource);
        await using var store = db.CreateStore();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var migrate = store.MigrateAsync(cancel.Token);
        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 2, "the store waits for the lock");

        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => migrate).Should().ThrowAsync<OperationCanceledException>();
        await Polling.UntilAsync(
            async () => await db.AppLockSessionsAsync(Resource) is [{ Granted: true } only] && only.Session == holder.ServerProcessId,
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

        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 0, "the migration's session has ended");
        await using var other = db.CreateStore();
        (await other.MigrateAsync(Ct)).Should().BeEmpty("another store takes the lock at once and finds nothing to apply");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-24")]
    public async Task FailedMigration_ReleasesTheLock_AndChangesNothing_SoTheNextMigrationAppliesIt()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using (var migrated = reference.CreateStore())
        {
            await migrated.MigrateAsync(Ct);
        }

        await using var db = await server.CreateDatabaseAsync();
        // A table of the migration's name without its columns: the migration keeps it, then fails at its first index.
        await db.ExecuteAsync("CREATE SCHEMA bellhop;");
        await db.ExecuteAsync("CREATE TABLE bellhop.jobs (blocker int);");
        await using var store = db.CreateStore();

        await FluentActions.Awaiting(() => store.MigrateAsync(Ct)).Should().ThrowAsync<SqlException>();

        await Polling.UntilAsync(async () => (await db.AppLockSessionsAsync(Resource)).Count == 0, "the failed migration's session has ended");
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(0, "the migration's transaction was rolled back");
        (await db.ScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(N'bellhop.store_state', N'U') IS NULL THEN 1 ELSE 0 END")).Should().Be(1);
        await db.ExecuteAsync("DROP TABLE bellhop.jobs;");
        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(EmbeddedMigrations.All.Select(m => m.Version), "the lock is free again");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task SchemasInOneDatabase_HaveLocksOfTheirOwn_SoOneMigratesWhileTheOtherIsLocked()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var holder = await HoldLockAsync(db, Resource);
        await using var store = db.CreateStore("orders_jobs");

        var applied = await store.MigrateAsync(Ct);

        applied.Should().NotBeEmpty("the lock of \"bellhop\" does not hold up \"orders_jobs\"");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public void MigrationLockResource_IsFixedForASchemaName_AndDiffersBetweenSchemas()
    {
        // Nodes and scripts of different releases share the lock only while the name stays the same.
        AppLockResource.Migration("bellhop").Should().Be("bellhop:migration:bellhop");
        AppLockResource.Migration("orders_jobs").Should().NotBe(AppLockResource.Migration("bellhop"));
        AppLockResource.Migration("bellhop").Should().NotBe(AppLockResource.Controls("bellhop")).And.NotBe(AppLockResource.ConcurrencyLimits("bellhop"));
        AppLockResource.Migration(new string('a', SchemaName.MaxLength)).Length.Should().BeLessThanOrEqualTo(AppLockResource.MaxLength);
    }

    /// <summary>
    /// Starts every node of the cluster while the test holds the migration lock, so each reads version 0 and waits for
    /// the lock; then holds the migration part-way with a <see cref="MigrationBlocker"/> and lets the lock go. One node
    /// takes it and waits at the blocker. Holding the lock first keeps a node from starting after the migration began:
    /// it would wait at its read of the schema version instead, as SQL Server's OBJECT_ID waits for a table another
    /// transaction is creating.
    /// </summary>
    /// <returns>The starts, the blocker, and the session and position of the node that holds the lock.</returns>
    private static async Task<(Task<Exception?>[] Starts, MigrationBlocker Blocker, int HolderSession, int Holder)> StartBehindTheBlockerAsync(
        TestDatabase db, SqlServerCluster cluster, CancellationToken[]? tokens = null)
    {
        Task<Exception?>[] starts;
        MigrationBlocker blocker;
        await using (await HoldLockAsync(db, Resource))
        {
            starts = [.. Enumerable.Range(0, cluster.Nodes.Count).Select(i => cluster.TryStartAsync(i, tokens?[i]))];
            await Polling.UntilAsync(
                async () => (await db.AppLockSessionsAsync(Resource)).Count(s => !s.Granted) == cluster.Nodes.Count,
                "every node waits for the test's lock");
            blocker = await MigrationBlocker.StartAsync(db);
        }

        var session = await blocker.WaitForBlockedSessionAsync();
        return (starts, blocker, session, SqlServerCluster.NodeOf(await db.ApplicationOfAsync(session)));
    }

    /// <summary>
    /// A session of the test's own, never pooled, that holds the application lock until it is disposed, as another node
    /// migrating would.
    /// </summary>
    private static async Task<SqlConnection> HoldLockAsync(TestDatabase db, string resource)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var take = new SqlCommand(
            "DECLARE @result int; EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session'; SELECT @result;",
            connection);
        take.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = resource });
        ((int)(await take.ExecuteScalarAsync(Ct))!).Should().Be(0, "the lock is free");
        return connection;
    }
}
