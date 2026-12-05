using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store gives a job one claim however many nodes claim it at once, and takes each expired lease back
/// once: it runs the conformance suite's <see cref="ClaimConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ClaimConformanceTests : ClaimConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
