using Bellhop.Dashboard.Tests.TestSupport;


namespace Bellhop.PostgreSql.Tests.Dashboard;

/// <summary>
/// A node that maps only the dashboard and a worker node over the PostgreSQL store, on a database of its own: a limit
/// changed through the dashboard judges the worker's next claim (<see cref="ThrottleNodeChecks"/>, shared with the
/// in-memory store's tests).
/// </summary>
public sealed class DashboardThrottleNodeTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-309")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-37")]
    public async Task ALimitChangedOnTheDashboardNode_JudgesTheWorkerNodesNextClaim_AndLeavesItsRunningJobsAlone()
    {
        await using var store = await PostgresConformanceStore.CreateAsync(server);

        await ThrottleNodeChecks.ALimitChangedOnTheDashboardNode_JudgesTheWorkerNodesNextClaim_AndLeavesItsRunningJobsAloneAsync(store);
    }
}
