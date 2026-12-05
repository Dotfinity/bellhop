using Bellhop.Storage.Conformance;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// A node that maps only the dashboard and a worker node over one in-memory store: a limit changed through the dashboard
/// judges the worker's next claim (<see cref="ThrottleNodeChecks"/>, which the PostgreSQL tests run too).
/// </summary>
public sealed class DashboardThrottleNodesTests
{
    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-309")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    public async Task ALimitChangedOnTheDashboardNode_JudgesTheWorkerNodesNextClaim_AndLeavesItsRunningJobsAlone()
    {
        await using var store = new InMemoryConformanceStore();

        await ThrottleNodeChecks.ALimitChangedOnTheDashboardNode_JudgesTheWorkerNodesNextClaim_AndLeavesItsRunningJobsAloneAsync(store);
    }
}
