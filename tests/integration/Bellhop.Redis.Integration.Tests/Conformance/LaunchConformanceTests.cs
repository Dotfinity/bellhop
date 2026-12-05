using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store records dashboard launches, each under an id above every earlier one of its namespace, and keeps the newest a record asks for however many nodes record at once: it runs the conformance suite's <see cref="LaunchConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class LaunchConformanceTests(RedisServer server) : LaunchConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
