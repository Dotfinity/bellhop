using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store evaluates alert rules from every namespace the register of namespaces names: the events its scripts
/// log with the transitions that make them, the lost nodes its heartbeats keep, and the conditions read again each time,
/// firing, marking and moving the rule's version on in one script that checks the lease: it runs the conformance suite's
/// <see cref="NotificationEvaluationConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
public sealed class NotificationEvaluationConformanceTests(RedisServer server) : NotificationEvaluationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
