using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The Redis store keeps a namespace's jobs and what belongs to them under the namespace's hash tag, and shares the
/// processing controls, throttles, recurring job names and notification state under the shared tag: it runs the
/// conformance suite's <see cref="NamespaceConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-58")]
public sealed class NamespaceConformanceTests(RedisServer server) : NamespaceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
