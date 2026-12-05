using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// The bulk requeue, cancel and delete by tag on the SQL Server store, each test on a database of its own, with the second worker node on a connection of its own, while worker nodes run the tagged jobs
/// and their handlers tag more (<see cref="TaggedJobsRaceChecks"/>, shared with the other stores' tests).
/// </summary>
public sealed class TaggedJobsRaceTests(SqlServerServer server)
{
    [Theory]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    [Trait("Req", "TECH-40")]
    [InlineData("requeue")]
    [InlineData("cancel")]
    [InlineData("delete")]
    public async Task TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJob(string action)
    {
        await using var store = await CreateAsync();

        await TaggedJobsRaceChecks.TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJobAsync(store, action);
    }

    private async Task<ConformanceStore> CreateAsync() => await SqlServerConformanceStore.CreateAsync(server);
}
