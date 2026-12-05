using Bellhop.Dashboard.Tests.TestSupport;


namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// Two dashboard nodes over the Redis store, under a key prefix of its own:
/// keys created, revoked and expired on either hold on the other (<see cref="ApiKeyNodeChecks"/>, shared with the
/// other stores' tests).
/// </summary>
public sealed class DashboardApiKeyNodeTests(RedisServer server)
{
    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "TECH-70")]
    public async Task AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOther()
    {
        await using var store = await RedisConformanceStore.CreateAsync(server);

        await ApiKeyNodeChecks.AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOtherAsync(store);
    }
}
