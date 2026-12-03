using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store records dashboard launches, each under an id above every earlier one of its namespace, and keeps
/// the newest a record asks for: it runs the conformance suite's <see cref="LaunchConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class LaunchConformanceTests : LaunchConformance
{
    // The in-memory store's calls are cheap, so it makes more random runs than the suite asks.
    protected override int RandomRuns => 40;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
