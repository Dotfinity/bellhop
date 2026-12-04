using static Bellhop.Storage.Conformance.Checks.JobIndexChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// The secondary index (<see cref="IJobIndex"/>): entries added and removed once, also from several nodes at once, paged in
/// one strict order of the store's own and counted as paged, compared exactly as given, refused when they break the
/// argument rules, and kept apart from the job's own tags and correlation id.
/// </summary>
public abstract class JobIndexConformance : StoreConformance
{
    /// <summary>An entry is added once and removed once, needs no job record, and leaves the other entries.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    public Task AnEntry_IsAddedOnce_AndRemovedOnce_AndNeedsNoJobRecord() =>
        StoreCheckAsync(s => AnEntry_IsAddedOnce_AndRemovedOnce_AndNeedsNoJobRecordAsync(s.Store));

    /// <summary>
    /// Paging through a value returns each id once, in pages of the size asked for, in one strict order that every read
    /// repeats and that a page after any id continues; the count is the number of ids paged.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    public Task PagingThroughAValue_ReturnsEachIdOnce_InPagesOfTheSize_InOneStrictOrderEveryReadRepeats() =>
        StoreCheckAsync(s => PagingThroughAValue_ReturnsEachIdOnce_InPagesOfTheSize_InOneStrictOrderEveryReadRepeatsAsync(s.Store, count: 25));

    /// <summary>Index names and values are compared ordinally and exactly as given, the longest allowed included.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    public Task NamesAndValues_AreComparedOrdinallyAndExactlyAsGiven() =>
        StoreCheckAsync(s => NamesAndValues_AreComparedOrdinallyAndExactlyAsGivenAsync(s.Store));

    /// <summary>Arguments that break the rules, null arguments and cancelled calls are refused by every call, and change nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    public Task ArgumentsBreakingTheRules_AndCancelledCalls_AreRefusedByEveryCall_AndChangeNothing() =>
        StoreCheckAsync(s => ArgumentsBreakingTheRules_AndCancelledCalls_AreRefusedByEveryCall_AndChangeNothingAsync(s.Store));

    /// <summary>Entries changed directly under the tag and correlation-id indexes leave the job's tags and correlation id.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    public Task EntriesAddedOrRemovedDirectly_UnderTheTagAndCorrelationIdIndexes_LeaveTheJobsTagsAndCorrelationId() =>
        StoreCheckAsync(s => EntriesAddedOrRemovedDirectly_UnderTheTagAndCorrelationIdIndexes_LeaveTheJobsTagsAndCorrelationIdAsync(s.Store));

    /// <summary>Many callers on several nodes adding, then removing, one entry at once change it exactly once each time.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-31")]
    public Task ManyCallersAddingOrRemovingOneEntryAtOnce_ChangeItOnce() =>
        StoreCheckAsync(async s => await ManyCallersAddingOrRemovingOneEntryAtOnce_ChangeItOnceAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));
}
