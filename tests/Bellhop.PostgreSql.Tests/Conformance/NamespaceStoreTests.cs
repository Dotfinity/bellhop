using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps jobs and what belongs to them per namespace in one schema, and shares the rest by name: it
/// runs the conformance suite's <see cref="NamespaceConformance"/>, each test on a database of its own with both
/// namespaces bound through <see cref="PostgreSqlJobStore.ForNamespace"/>. The cases after it are about ForNamespace
/// itself.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class NamespaceStoreTests(PostgresServer server) : NamespaceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ForNamespace_GivesOneStorePerName_ThisStoreForItsOwn_AndTheSameFamilyFromAnyOfThem()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = db.CreateStore();
        await using var other = db.CreateStore();

        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");

        orders.Should().NotBeSameAs(root);
        billing.Should().NotBeSameAs(orders);
        root.ForNamespace("orders").Should().BeSameAs(orders, "a namespace has one store over the same connections");
        root.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "a store is its own namespace's");
        orders.ForNamespace("orders").Should().BeSameAs(orders);
        orders.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "a view gives the store it was created from for that one's namespace");
        orders.ForNamespace("billing").Should().BeSameAs(billing);
        root.ForNamespace("audit").Should().BeSameAs(billing.ForNamespace("audit"), "a namespace first bound from any view is the family's");
        other.ForNamespace("orders").Should().NotBeSameAs(orders, "another store has views of its own");
        await using var ofOrders = db.CreateStore(namespaceName: "orders");
        ofOrders.ForNamespace("orders").Should().BeSameAs(ofOrders, "a store created for a namespace is that namespace's");
        ofOrders.ForNamespace(StoreNamespace.Default).Should().NotBeSameAs(ofOrders);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("1orders")]
    [InlineData("orders-eu")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    public async Task ForNamespace_AndTheConstructor_RefuseAnInvalidName(string name)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = db.CreateStore();

        FluentActions.Invoking(() => root.ForNamespace(name)).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("namespaceName");
        FluentActions.Invoking(() => db.CreateStore(namespaceName: name)).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("namespaceName");
        FluentActions.Invoking(() => root.ForNamespace(null!)).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("namespaceName");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task Views_ShareTheCreatingStoresConnections_DisposingOneDoesNothing_AndDisposingTheCreatingStoreEndsThemAll()
    {
        await using var db = await server.CreateDatabaseAsync();
        var root = await db.CreateMigratedStoreAsync();
        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");
        JobId ofOrders;
        try
        {
            await root.GetUtcNowAsync(Ct);
            var sessions = await SessionsAsync(db);
            ofOrders = (await orders.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            await billing.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
            (await orders.GetJobAsync(ofOrders, Ct)).Should().NotBeNull();
            (await billing.GetQueueDepthsAsync(Ct)).Should().Equal(new Dictionary<string, long> { ["default"] = 1 });

            (await SessionsAsync(db)).Should().Be(sessions, "the views run on the creating store's pool, which already held a connection");

            await orders.DisposeAsync();
            orders.Dispose();
            await billing.DisposeAsync();

            (await orders.GetJobAsync(ofOrders, Ct)).Should().NotBeNull("disposing a view leaves it and the connections it shares working");
            (await billing.GetQueueDepthsAsync(Ct)).Should().ContainKey("default");
            (await root.GetUtcNowAsync(Ct)).Should().BeAfter(DateTimeOffset.MinValue);
            root.ForNamespace("orders").Should().BeSameAs(orders, "a disposed view is still the namespace's");
        }
        finally
        {
            await root.DisposeAsync();
        }

        await FluentActions.Awaiting(() => orders.GetJobAsync(ofOrders, Ct)).Should().ThrowAsync<ObjectDisposedException>("the creating store closed the connections its views share");
        await FluentActions.Awaiting(() => billing.GetUtcNowAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
        await Polling.UntilAsync(async () => await SessionsAsync(db) == 0, "the creating store's connections are closed");
    }

    /// <summary>The sessions connected to the test's database, besides the one asking.</summary>
    private static Task<long> SessionsAsync(TestDatabase db) =>
        db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");
}
