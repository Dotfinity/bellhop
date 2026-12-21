using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store decides each occurrence of a recurring job against the earlier ones of its name, and starts the
/// waiting ones in turn: it runs the conformance suite's <see cref="OccurrenceConformance"/>, each test under a key
/// prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
public sealed class OccurrenceConformanceTests(RedisServer server) : OccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
