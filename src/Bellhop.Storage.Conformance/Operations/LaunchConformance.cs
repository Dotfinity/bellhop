using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage.Conformance.Jobs;
using static Bellhop.Storage.Conformance.Checks.LaunchStoreChecks;

namespace Bellhop.Storage.Conformance.Operations;

/// <summary>
/// Dashboard launch records: each recorded under an id above every earlier one of its namespace, read back exactly as
/// given, listed newest first, and pruned to the newest a record keeps in the same atomic step, races across nodes
/// included; a launch touching no job and outliving the one it names.
/// </summary>
public abstract class LaunchConformance : StoreConformance
{
    /// <summary>
    /// A recorded launch of each kind is stored exactly, its time at the store's resolution, under a positive id above every
    /// earlier one, and listed newest first.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public Task ARecordedLaunch_IsStoredExactly_UnderAnIdAboveEveryEarlierOne_AndListedNewestFirst() =>
        StoreCheckAsync(s => ARecordedLaunch_IsStoredExactly_UnderAnIdAboveEveryEarlierOne_AndListedNewestFirstAsync(s.Store, s.TimeResolution));

    /// <summary>The list holds at most the count asked for, the newest launches, however many there are.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public Task TheList_HoldsAtMostMaxCount_OfTheNewest() =>
        StoreCheckAsync(s => TheList_HoldsAtMostMaxCount_OfTheNewestAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// A record removes the oldest launches past the number it keeps, and leaves exactly the newest that many, whether it
    /// keeps as many as the record before, more, fewer, one or the most allowed.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public Task Keep_RemovesTheOldest_AndLeavesExactlyTheNewestItKeeps() =>
        StoreCheckAsync(s => Keep_RemovesTheOldest_AndLeavesExactlyTheNewestItKeepsAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Invalid launches, counts to keep or list, a job id of a form no store gives and cancelled calls are refused with the
    /// documented exception, the message never quoting the value, and nothing is stored.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public Task InvalidArguments_AreRefusedWithTheDocumentedException_WithoutQuotingThem_AndNothingIsStored() =>
        StoreCheckAsync(s => InvalidArguments_AreRefusedWithTheDocumentedException_WithoutQuotingThem_AndNothingIsStoredAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Recording a launch changes neither the job it names, nor its history, nor the recurring jobs, and deleting the job
    /// leaves the launch.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public Task ALaunch_TouchesNoJob_AndOutlivesTheJobItNames() =>
        StoreCheckAsync(s => ALaunch_TouchesNoJob_AndOutlivesTheJobItNamesAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Records from several nodes at once each get an id of their own, above every id before them, and once they all
    /// returned exactly the newest launches the records keep remain, whether they keep fewer than they record or more.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public Task RecordsAtOnceFromSeveralNodes_GetIdsOfTheirOwn_AndLeaveExactlyTheNewestKept() =>
        StoreCheckAsync(async s => await RecordsAtOnceFromSeveralNodes_GetIdsOfTheirOwn_AndLeaveExactlyTheNewestKeptAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>
    /// A launch of namespace A is not listed in B, and records in B keeping one leave A's launches, as A's leave B's.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ALaunchOfA_IsNotListedInB_AndBKeepsItsOwn(string a, string b) =>
        StoreCheckAsync(
            async s => await ALaunchOfA_IsNotListedInB_AndBKeepsItsOwnAsync(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), s.TimeResolution),
            StoreCapabilities.Namespaces);

    /// <summary>
    /// After every step of a seeded random run of records keeping between one and six launches and of lists, the launches
    /// are exactly those a model keeps; a failure names its seed.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-31")]
    public async Task AfterEveryStepOfARandomRun_TheLaunchesAreExactlyThoseTheModelKeeps()
    {
        const int steps = 60;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(RandomRunCount, random => StoreCheckAsync(s => RandomRunAsync(s.Store, s.TimeResolution, random, steps, seen)));

        var least = RandomRunCount / 2;
        foreach (var move in Moves)
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThan(
                least, "the runs make \"{0}\" often enough to test it; they made {1}", move, string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal)));
        }
    }
}
