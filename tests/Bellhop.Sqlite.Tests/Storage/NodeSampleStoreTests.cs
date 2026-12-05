using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// Node metrics samples on the SQLite store, each test on a database file of its own, which both worker nodes share: one sample write per NodeSampleInterval, old samples pruned
/// by worker nodes only, each once (<see cref="NodeSampleNodeChecks"/>, shared with the other stores' tests).
/// </summary>
public sealed class NodeSampleStoreTests
{
    [Fact]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-42")]
    public async Task ARunningNode_WritesExactlyOneSamplePerInterval_ThroughTheStore()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.ARunningNode_WritesExactlyOneSamplePerInterval_ThroughTheStoreAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-42")]
    public async Task AWorkerNodesPruning_RemovesTheSamplesOlderThanNodeSampleRetention_AndKeepsTheYounger()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.AWorkerNodesPruning_RemovesTheSamplesOlderThanNodeSampleRetention_AndKeepsTheYoungerAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "TECH-42")]
    public async Task ANodeWithoutTheWorker_RemovesNoSample_HoweverOld()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.ANodeWithoutTheWorker_RemovesNoSample_HoweverOldAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-42")]
    public async Task TwoWorkerNodesPruningAtOnce_RemoveEachOldSampleOnce_KeepEveryYoungOne_AndLogNoError()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.TwoWorkerNodesPruningAtOnce_RemoveEachOldSampleOnce_KeepEveryYoungOne_AndLogNoErrorAsync(store);
    }

    private static async Task<ConformanceStore> CreateAsync() => await SqliteConformanceStore.CreateAsync(TestContext.Current.CancellationToken);
}
