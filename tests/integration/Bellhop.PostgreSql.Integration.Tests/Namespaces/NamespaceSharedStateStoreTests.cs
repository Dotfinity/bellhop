using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// What namespaces on one PostgreSQL schema share, under concurrency: a queue's concurrency limit and a concurrency key's
/// Max count the processing jobs of every namespace, also when stores of two namespaces, each on a pool of its own,
/// claim at once; and the one LISTEN/NOTIFY channel wakes a namespace's wait for work on another's write, after which
/// its claim simply finds nothing.
/// </summary>
public sealed class NamespaceSharedStateStoreTests(PostgresServer server)
{
    private const int _storesPerNamespace = 6;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    private static readonly string[] _namespaces = ["orders", "billing"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-110")]
    [Trait("Req", "TECH-37")]
    public async Task ClaimsOfTwoNamespacesRacingForALimitedQueue_TakeNoMoreSlotsBetweenThemThanItsLimit()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var stores = await StoresAsync(db);
        foreach (var (_, store) in stores.All)
        {
            for (var i = 0; i < 4; i++)
            {
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "limited"), "client", Ct);
            }
        }

        (await stores.All[0].Store.SetQueueConcurrencyLimitAsync("limited", 3, Ct)).Should().BeTrue();
        await OneNamespaceFillsTheRestAsync(db, stores, "limited", 3);

        for (var round = 0; round < 5; round++)
        {
            var claims = await ClaimAtOnceAsync(stores, "limited");

            claims.Should().HaveCount(3, "round {0}: the limit is the queue's, whichever namespace claims", round);
            (await ProcessingAsync(db)).Should().Be(3, "round {0}", round);
            await EndAsync(claims);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-37")]
    public async Task ClaimsOfTwoNamespacesRacingForJobsOfOneConcurrencyKey_HoldNoMoreBetweenThemThanItsMax()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var stores = await StoresAsync(db);
        foreach (var (_, store) in stores.All)
        {
            for (var i = 0; i < 4; i++)
            {
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "keyed", concurrencyKey: "tenant:7"), "client", Ct);
            }
        }

        (await stores.All[^1].Store.SetConcurrencyKeyMaxAsync("tenant:7", 2, Ct)).Should().BeTrue();
        await OneNamespaceFillsTheRestAsync(db, stores, "keyed", 2);

        for (var round = 0; round < 5; round++)
        {
            var claims = await ClaimAtOnceAsync(stores, "keyed");

            claims.Should().HaveCount(2, "round {0}: the key's Max counts the holders of every namespace", round);
            (await ProcessingAsync(db)).Should().Be(2, "round {0}", round);
            await EndAsync(claims);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-38")]
    public async Task ACreateInB_WakesAsWaitForWork_ThroughTheSharedChannel_AndAsClaimAfterItFindsNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        await using var waiter = db.CreateStore(namespaceName: "orders");
        var billing = root.ForNamespace("billing");

        // The first wait connects and ends; a write committed before the waiter listened never reaches it.
        await waiter.WaitForWorkAsync(Ct).WaitAsync(_timeout, Ct);
        var wait = waiter.WaitForWorkAsync(Ct);
        await Task.Delay(200, Ct);
        wait.IsCompleted.Should().BeFalse("nothing arrived since the waiter connected");

        await billing.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);

        await wait.WaitAsync(_timeout, Ct);
        (await waiter.ClaimJobAsync(new JobClaim("orders-node", ["default"], ["PlainJob"], _lease), Ct))
            .Should().BeNull("the wake-up is the whole schema's, the job is billing's");
        (await billing.ClaimJobAsync(new JobClaim("billing-node", ["default"], ["PlainJob"], _lease), Ct)).Should().NotBeNull();
    }

    /// <summary>
    /// Billing takes one slot, orders the rest, and then neither namespace can claim another: the slots are counted
    /// across both. Every claim then ends.
    /// </summary>
    private static async Task OneNamespaceFillsTheRestAsync(TestDatabase db, Stores stores, string queue, int slots)
    {
        var billing = stores.All.First(s => s.Namespace == "billing").Store;
        var orders = stores.All.First(s => s.Namespace == "orders").Store;
        var claims = new List<(PostgreSqlJobStore Store, ClaimedJob Claimed)> { (billing, (await billing.ClaimJobAsync(Claim("billing-node", queue), Ct))!) };
        for (var i = 1; i < slots; i++)
        {
            claims.Add((orders, (await orders.ClaimJobAsync(Claim("orders-node", queue), Ct))!));
        }

        claims.Should().OnlyContain(c => c.Claimed != null, "the {0} slots are free", slots);
        (await billing.ClaimJobAsync(Claim("billing-node", queue), Ct)).Should().BeNull("orders' jobs hold the slots billing would take");
        (await orders.ClaimJobAsync(Claim("orders-node", queue), Ct)).Should().BeNull("billing's job holds a slot orders would take");
        (await ProcessingAsync(db)).Should().Be(slots);
        await EndAsync(claims);
    }

    private static JobClaim Claim(string node, string queue) => new(node, [queue], ["PlainJob"], _lease);

    private static async Task<List<(PostgreSqlJobStore Store, ClaimedJob Claimed)>> ClaimAtOnceAsync(Stores stores, string queue)
    {
        using var barrier = new Barrier(stores.All.Count);
        var claims = await Task.WhenAll(stores.All.Select((s, i) => Task.Run(
            async () =>
            {
                barrier.SignalAndWait(Ct);
                return (s.Store, Claimed: await s.Store.ClaimJobAsync(new JobClaim($"{s.Namespace}-node-{i}", [queue], ["PlainJob"], _lease), Ct));
            },
            Ct)));
        return [.. claims.Where(c => c.Claimed is not null).Select(c => (c.Store, c.Claimed!))];
    }

    private static async Task EndAsync(List<(PostgreSqlJobStore Store, ClaimedJob Claimed)> claims)
    {
        foreach (var (store, claimed) in claims)
        {
            (await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, claimed.Job.LeaseOwner!, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }
    }

    private static Task<long> ProcessingAsync(TestDatabase db) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing}");

    private static async Task<Stores> StoresAsync(TestDatabase db)
    {
        await (await db.CreateMigratedStoreAsync()).DisposeAsync();
        return new Stores([.. Enumerable.Range(0, _storesPerNamespace * _namespaces.Length)
            .Select(i => _namespaces[i % _namespaces.Length])
            .Select(ns => (ns, db.CreateStore(namespaceName: ns)))]);
    }

    /// <summary>Stores of both namespaces on the database, each on a connection pool of its own.</summary>
    private sealed class Stores(List<(string Namespace, PostgreSqlJobStore Store)> all) : IAsyncDisposable
    {
        public List<(string Namespace, PostgreSqlJobStore Store)> All => all;

        public async ValueTask DisposeAsync()
        {
            foreach (var (_, store) in all)
            {
                await store.DisposeAsync();
            }
        }
    }
}
