using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store's rule evaluations check the lease and the version they read in the script that fires, so evaluations
/// at once, and a lease that moves between nodes, deliver each event once per rule name: it runs the conformance suite's
/// <see cref="NotificationEvaluationRaceConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-12")]
public sealed class NotificationEvaluationRaceConformanceTests(RedisServer server) : NotificationEvaluationRaceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
