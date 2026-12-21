using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Jobs;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store counts its jobs by state, and the successes and failed attempts of the window before its time:
/// it runs the conformance suite's <see cref="JobCountsConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class JobCountsConformanceTests : JobCountsConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
