using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps dashboard API key records, each name and hash held by one key of its namespace, and moves
/// them by revoke and expire: it runs the conformance suite's <see cref="ApiKeyConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ApiKeyConformanceTests : ApiKeyConformance
{
    // The in-memory store's calls are cheap, so it makes more random runs than the suite asks.
    protected override int RandomRuns => 40;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
