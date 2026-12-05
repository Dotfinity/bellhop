using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps one notification lease for every namespace in a store-wide hash, and checks it in the same
/// script as every write under it, judged by the server's clock: it runs the conformance suite's
/// <see cref="NotificationConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
public sealed class NotificationConformanceTests(RedisServer server) : NotificationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
