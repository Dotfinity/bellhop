using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store promotes each due job once however many nodes promote at once, and reports how soon the next one of
/// its namespace falls due within the look-ahead: it runs the conformance suite's <see cref="PromotionConformance"/>,
/// each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class PromotionConformanceTests(RedisServer server) : PromotionConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
