using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps continuations and chains in a set of awaiting continuations per job, and resolves them in the
/// script that finishes, cancels or removes their parent: it runs the conformance suite's <see cref="ContinuationConformance"/>,
/// each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
public sealed class ContinuationConformanceTests(RedisServer server) : ContinuationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
