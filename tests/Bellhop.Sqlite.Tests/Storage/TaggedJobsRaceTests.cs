using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// The bulk requeue, cancel and delete by tag on the SQLite store, each test on a database file of its own, which every node shares, while worker nodes run the tagged jobs
/// and their handlers tag more (<see cref="TaggedJobsRaceChecks"/>, shared with the other stores' tests).
/// </summary>
public sealed class TaggedJobsRaceTests
{
    [Theory]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    [Trait("Req", "TECH-42")]
    [InlineData("requeue")]
    [InlineData("cancel")]
    [InlineData("delete")]
    public async Task TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJob(string action)
    {
        await using var store = await CreateAsync();

        await TaggedJobsRaceChecks.TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJobAsync(store, action);
    }

    private static async Task<ConformanceStore> CreateAsync() => await SqliteConformanceStore.CreateAsync(TestContext.Current.CancellationToken);
}
