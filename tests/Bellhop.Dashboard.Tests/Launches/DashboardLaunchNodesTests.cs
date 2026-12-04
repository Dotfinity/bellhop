using Bellhop.Storage.Conformance;

namespace Bellhop.Dashboard.Tests.Launches;

/// <summary>
/// Two dashboard nodes over one in-memory store: a launch on either is stored with its principal and listed on both
/// (<see cref="LaunchNodeChecks"/>, which the PostgreSQL tests run too).
/// </summary>
public sealed class DashboardLaunchNodesTests
{
    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-300")]
    public async Task ALaunchOnEitherNode_IsStoredWithItsPrincipal_AndListedOnBoth_AndARejectedOneOnNeither()
    {
        await using var store = new InMemoryConformanceStore();

        await LaunchNodeChecks.ALaunchOnEitherNode_IsStoredWithItsPrincipal_AndListedOnBoth_AndARejectedOneOnNeitherAsync(store);
    }
}
