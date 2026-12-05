using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The bulk requeue, cancel and delete by tag on the Redis store, each test on a key prefix of its own, with the second worker node on a store of its own, while worker nodes run the tagged jobs
/// and their handlers tag more (<see cref="TaggedJobsRaceChecks"/>, shared with the other stores' tests).
/// </summary>
public sealed class TaggedJobsRaceTests(RedisServer server)
{
    [Theory]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    [Trait("Req", "TECH-70")]
    [InlineData("requeue")]
    [InlineData("cancel")]
    [InlineData("delete")]
    public async Task TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJob(string action)
    {
        await using var store = await CreateAsync();

        await TaggedJobsRaceChecks.TaggedAction_RacingWorkerNodesAndTaggers_CountsEachJobOfItsSnapshotOnce_ChangesEachWhollyAtMostOnce_AndTouchesNoLaterJobAsync(store, action);
    }

    private async Task<ConformanceStore> CreateAsync() => await RedisConformanceStore.CreateAsync(server);
}
