using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store, which reports neither transactional enqueue nor push notifications, refuses a create in a
/// transaction and ends a wait for work only at its token: it runs the conformance suite's
/// <see cref="CapabilityConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class CapabilityStoreTests : CapabilityConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
