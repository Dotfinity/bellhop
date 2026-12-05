using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The Redis store's capability set on a running server: no transactional enqueue, so an application's transaction is
/// refused and writes nothing, and push notifications, result storage and namespaces, the same on every read and node.
/// The checks of the conformance suite that need no job-lifecycle script run here against the store; the
/// whole suite runs once the lifecycle scripts exist.
/// </summary>
public sealed class CapabilityTests(RedisServer server) : RedisTest(server)
{
    // Its tests check that nothing but what they name is written, and none claims.
    protected override bool SeedsGeneration => false;

    [Fact]
    [Trait("Req", "REQ-512")]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "TECH-33")]
    public async Task HostWithUseRedis_EnqueueingInAnApplicationsTransaction_IsRefused_NamingTheCapabilityAndTheStore_AndWritesNoKey()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();
        var keys = await Scope.KeysAsync();
        var layout = await Server.AdminDatabase.HashGetAllAsync(Scope.Prefix + "{_shared}:store");
        var sent = (await Scope.RecordedAsync()).Count;
        await using var transaction = new ForeignTransaction();

        var refusal = await FluentActions.Awaiting(() => host.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), new EnqueueOptions { Transaction = transaction }, Ct))
            .Should().ThrowAsync<NotSupportedException>();

        refusal.Which.Message.Should().StartWith("The store Bellhop.Redis.Storage.RedisJobStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)")
            .And.Contain("nothing was stored");
        (await Scope.KeysAsync()).Should().Equal(keys, "no key is written");
        (await Server.AdminDatabase.HashGetAllAsync(Scope.Prefix + "{_shared}:store")).Should().BeEquivalentTo(layout);
        (await Scope.RecordedAsync()).Should().HaveCount(sent, "the refusal sends nothing to the server");
        keys.Should().Equal(Scope.Prefix + "{_shared}:store");
    }

    [Fact]
    [Trait("Req", "REQ-512")]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "TECH-105")]
    public async Task Capabilities_AreTheSameAtEveryRead_OnEveryNodeAndNamespace()
    {
        await using var conformance = await RedisConformanceStore.CreateAsync(Scope);
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();
        IReadOnlyList<IJobStore> nodes = [conformance.Store, await conformance.OpenNodeAsync(Ct), await conformance.ForNamespaceAsync("billing", Ct), host.Store];

        await SchemaChecks.TheCapabilities_AreTheSameAtEveryRead_OnEveryNodeAsync(nodes);

        (await host.Store.GetCapabilitiesAsync(Ct)).Should().Be(StoreCapabilities.PushNotifications | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-70")]
    [Trait("Req", "REQ-512")]
    [Trait("Req", "REQ-153")]
    public async Task Conformance_CreatingInATransactionWithoutTheCapability_IsNotSupported_AndStoresNothing()
    {
        await using var conformance = await RedisConformanceStore.CreateAsync(Scope);

        await CapabilityChecks.CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothingAsync(conformance);

        (await Scope.KeysAsync()).Should().Equal(Scope.Prefix + "{_shared}:store");
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-70")]
    [Trait("Req", "TECH-56")]
    public async Task Conformance_TheStoredSchema_IsTheExpectedVersion_WhichTheStoreRunsOn_OnEveryNode()
    {
        await using var conformance = await RedisConformanceStore.CreateAsync(Scope);

        await SchemaChecks.TheStoredSchema_IsTheExpectedVersion_WhichTheStoreRunsOn_OnEveryNodeAsync(
            [conformance.Store, await conformance.OpenNodeAsync(Ct), await conformance.ForNamespaceAsync("billing", Ct)]);
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-70")]
    public async Task Conformance_AWaitForWork_WithACancelledToken_Throws()
    {
        await using var conformance = await RedisConformanceStore.CreateAsync(Scope);

        await CapabilityChecks.AWaitForWork_WithACancelledToken_ThrowsAsync(conformance.Store);
    }
}
