using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store pages its nodes, recurring jobs, API keys and queues: it runs the conformance suite's <see cref="PagedReadConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class PagedReadConformanceTests : PagedReadConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
