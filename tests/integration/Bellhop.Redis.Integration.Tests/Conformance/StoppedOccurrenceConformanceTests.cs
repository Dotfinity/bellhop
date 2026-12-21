using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store skips a recurring job's waiting occurrences in the write that pauses, orphans or removes it, and in
/// no other: it runs the conformance suite's <see cref="StoppedOccurrenceConformance"/>, each test under a key prefix
/// of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
[Trait("Req", "TECH-45")]
public sealed class StoppedOccurrenceConformanceTests(RedisServer server) : StoppedOccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
