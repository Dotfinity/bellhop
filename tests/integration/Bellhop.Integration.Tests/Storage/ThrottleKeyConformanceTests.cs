using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store reads the throttle keys with their settings, holders and waiting jobs: it runs the conformance suite's <see cref="ThrottleKeyConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ThrottleKeyConformanceTests : ThrottleKeyConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
