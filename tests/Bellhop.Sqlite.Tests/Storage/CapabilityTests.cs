using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>What the SQLite store reports it can do beyond the operations every store has.</summary>
public sealed class CapabilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-33")]
    public async Task Capabilities_AreTransactionalEnqueueResultStorageAndNamespaces_WithoutPushNotifications()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();

        var capabilities = await store.GetCapabilitiesAsync(Ct);

        capabilities.Should().Be(StoreCapabilities.TransactionalEnqueue | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
        (await store.ForNamespace("other").GetCapabilitiesAsync(Ct)).Should().Be(capabilities, "every namespace's store reports the same");
        File.Exists(db.FilePath).Should().BeFalse("reading the capabilities touches no file");
    }
}
