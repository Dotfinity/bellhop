using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Recurring;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store records a recurring job's last outcome in the write that caused it: it runs the conformance
/// suite's <see cref="LastOutcomeConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class LastOutcomeConformanceTests : LastOutcomeConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
