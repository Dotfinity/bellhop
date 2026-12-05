using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// Node metrics samples on the SQL Server store, each test on a database of its own, with the second worker node on a connection of its own: one sample write per NodeSampleInterval, old samples pruned
/// by worker nodes only, each once (<see cref="NodeSampleNodeChecks"/>, shared with the other stores' tests).
/// </summary>
public sealed class NodeSampleStoreTests(SqlServerServer server)
{
    [Fact]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-40")]
    public async Task ARunningNode_WritesExactlyOneSamplePerInterval_ThroughTheStore()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.ARunningNode_WritesExactlyOneSamplePerInterval_ThroughTheStoreAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-40")]
    public async Task AWorkerNodesPruning_RemovesTheSamplesOlderThanNodeSampleRetention_AndKeepsTheYounger()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.AWorkerNodesPruning_RemovesTheSamplesOlderThanNodeSampleRetention_AndKeepsTheYoungerAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "TECH-40")]
    public async Task ANodeWithoutTheWorker_RemovesNoSample_HoweverOld()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.ANodeWithoutTheWorker_RemovesNoSample_HoweverOldAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-40")]
    public async Task TwoWorkerNodesPruningAtOnce_RemoveEachOldSampleOnce_KeepEveryYoungOne_AndLogNoError()
    {
        await using var store = await CreateAsync();

        await NodeSampleNodeChecks.TwoWorkerNodesPruningAtOnce_RemoveEachOldSampleOnce_KeepEveryYoungOne_AndLogNoErrorAsync(store);
    }

    private async Task<ConformanceStore> CreateAsync() => await SqlServerConformanceStore.CreateAsync(server);
}
