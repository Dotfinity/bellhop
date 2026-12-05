using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store reads a recurring job's latest occurrences, newest first, with their jobs' state and latest attempt:
/// it runs the conformance suite's <see cref="RecurringHistoryConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class RecurringHistoryConformanceTests(RedisServer server) : RecurringHistoryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
