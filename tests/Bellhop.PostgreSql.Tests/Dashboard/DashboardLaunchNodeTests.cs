using Bellhop.Dashboard.Tests.TestSupport;


namespace Bellhop.PostgreSql.Tests.Dashboard;

/// <summary>
/// Two dashboard nodes over the PostgreSQL store, on a database of its own: a launch on either is stored with its
/// principal and listed on both (<see cref="LaunchNodeChecks"/>, shared with the in-memory store's tests).
/// </summary>
public sealed class DashboardLaunchNodeTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "TECH-37")]
    public async Task ALaunchOnEitherNode_IsStoredWithItsPrincipal_AndListedOnBoth_AndARejectedOneOnNeither()
    {
        await using var store = await PostgresConformanceStore.CreateAsync(server);

        await LaunchNodeChecks.ALaunchOnEitherNode_IsStoredWithItsPrincipal_AndListedOnBoth_AndARejectedOneOnNeitherAsync(store);
    }
}
