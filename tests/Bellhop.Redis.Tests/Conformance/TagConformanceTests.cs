using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps a job's tags and correlation id in its hash and files the job under each in the secondary index, in the step that creates or tags it: it runs the conformance suite's <see cref="TagConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class TagConformanceTests(RedisServer server) : TagConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
