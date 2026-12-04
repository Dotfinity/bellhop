using Bellhop.Storage.Conformance.Jobs;
using static Bellhop.Storage.Conformance.Checks.NodeSampleStoreChecks;

namespace Bellhop.Storage.Conformance.Operations;

/// <summary>
/// Node metrics samples: a sample read back exactly as written, by node ordinally and then by when it was taken; a node
/// and a time naming one sample, so a retried write stores it once; and a removal taking only samples older than its
/// time, at most as many as asked, each once however many nodes remove at once.
/// </summary>
public abstract class NodeSampleConformance : StoreConformance
{
    /// <summary>
    /// A written sample reads back exactly: its figures as written, doubles bit for bit, longs and ints at their largest,
    /// a node without the worker's missing figures kept missing, and its time at the store's resolution whatever its
    /// offset.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-31")]
    public Task AWrittenSample_ReadsBackExactly_ItsTimeAtTheStoresResolution() =>
        StoreCheckAsync(s => AWrittenSample_ReadsBackExactly_ItsTimeAtTheStoresResolutionAsync(s.Store, s.TimeResolution));

    /// <summary>Samples are read ordered by node, compared ordinally with case and accents, and then by when each was taken.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-31")]
    public Task Samples_AreRead_OrderedByNodeOrdinally_ThenByWhenTaken() =>
        StoreCheckAsync(s => Samples_AreRead_OrderedByNodeOrdinally_ThenByWhenTakenAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// A read returns the samples taken at or after its time, one taken at that very instant included and one a
    /// resolution step before it not, the time compared as an instant whatever its offset.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-31")]
    public Task ARead_ReturnsTheSamplesTakenAtOrAfterItsTime_OneAtThatVeryInstantIncluded() =>
        StoreCheckAsync(s => ARead_ReturnsTheSamplesTakenAtOrAfterItsTime_OneAtThatVeryInstantIncludedAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// A second write of a node and a time, with other figures or none of the worker's, changes nothing: the first sample
    /// stays; a sample of another time, or of another node, case included, is stored beside it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-31")]
    public Task ASecondWriteOfANodeAndTime_ChangesNothing_WhateverItsFigures() =>
        StoreCheckAsync(s => ASecondWriteOfANodeAndTime_ChangesNothing_WhateverItsFiguresAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Invalid samples and counts, and cancelled calls, are refused with the documented exception, and nothing is stored
    /// or removed.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-31")]
    public Task InvalidArguments_AreRefusedWithTheDocumentedException_AndNothingIsStoredOrRemoved() =>
        StoreCheckAsync(s => InvalidArguments_AreRefusedWithTheDocumentedException_AndNothingIsStoredOrRemovedAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// A removal removes only samples taken before its time, one taken at that very instant kept and one a resolution step
    /// before it removed, at most its count per call, and counts them; calls again remove the rest, then none.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-31")]
    public Task ARemoval_RemovesOnlySamplesTakenBeforeItsTime_AtMostItsCountPerCall_AndCountsThem() =>
        StoreCheckAsync(s => ARemoval_RemovesOnlySamplesTakenBeforeItsTime_AtMostItsCountPerCall_AndCountsThemAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// A sample of namespace A is not read or removed from B, and B may hold a sample of A's node and time, which A in
    /// turn does not see or remove.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ASampleOfA_IsNotReadOrRemovedFromB_AndBMayHoldOneOfItsNodeAndTime(string a, string b) =>
        StoreCheckAsync(
            async s => await ASampleOfA_IsNotReadOrRemovedFromB_AndBMayHoldOneOfItsNodeAndTimeAsync(
                await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), s.TimeResolution),
            StoreCapabilities.Namespaces);

    /// <summary>
    /// Removals from several nodes at once remove each old sample exactly once between them, their counts adding up to
    /// the old samples, and never one taken at or after their time.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-31")]
    public Task RemovalsAtOnce_RemoveEachOldSampleOnce_AndNoOther() =>
        StoreCheckAsync(async s => await RemovalsAtOnce_RemoveEachOldSampleOnce_AndNoOtherAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>
    /// Writes from several nodes at once store every sample, and of two writes of one node and time with different figures
    /// exactly one sample, whole.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-31")]
    public Task WritesAtOnce_StoreEverySample_AndOneOfEachNodeAndTime() =>
        StoreCheckAsync(async s => await WritesAtOnce_StoreEverySample_AndOneOfEachNodeAndTimeAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));
}
