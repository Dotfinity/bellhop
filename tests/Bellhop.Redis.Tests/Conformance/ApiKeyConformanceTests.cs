using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps dashboard API key records, each name and hash held by one key of its namespace, however many nodes create, revoke or expire them at once: it runs the conformance suite's <see cref="ApiKeyConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class ApiKeyConformanceTests(RedisServer server) : ApiKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
