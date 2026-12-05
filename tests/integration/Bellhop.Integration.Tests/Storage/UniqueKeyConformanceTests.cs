using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps one active job per unique key however many nodes create, reschedule or requeue with
/// it at once: it runs the conformance suite's <see cref="UniqueKeyConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class UniqueKeyConformanceTests : UniqueKeyConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
