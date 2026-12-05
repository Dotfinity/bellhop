using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Random runs of batches mixed with every way a job's state changes on the in-memory store, under the conformance
/// suite's <see cref="BatchPropertyConformance"/>, checked after every step against the rules of
/// <c>specs/model/jobs/Jobs_Flow.tla</c>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class BatchPropertyTests : BatchPropertyConformance
{
    // The in-memory store's calls are cheap, so it makes more random runs than the suite asks.
    protected override int RandomRuns => 40;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
