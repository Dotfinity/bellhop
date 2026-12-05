using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's rule evaluations as the lease moves between alerts nodes, under the conformance suite's
/// <see cref="NotificationEvaluationRaceConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class NotificationEvaluationRaceTests : NotificationEvaluationRaceConformance
{
    // The in-memory store's calls are cheap, so it runs more race rounds and random runs than the suite asks.
    protected override int RaceRounds => 50;

    protected override int RandomRuns => 40;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
