using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store decides a rule's firing and ends its rule cooldowns with their digests in the script that checks the
/// notification lease, reading the store-wide cooldowns in that step: it runs the conformance suite's
/// <see cref="NotificationCooldownConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
public sealed class NotificationCooldownConformanceTests(RedisServer server) : NotificationCooldownConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
