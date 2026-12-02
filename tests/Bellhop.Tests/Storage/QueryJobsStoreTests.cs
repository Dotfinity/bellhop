using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's jobs-list read, which the dashboard's jobs list pages through, under the conformance suite's
/// <see cref="QueryJobsConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class QueryJobsStoreTests : QueryJobsConformance
{
    // The in-memory store's calls are cheap, so it makes more random runs than the suite asks.
    protected override int RandomRuns => 40;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
