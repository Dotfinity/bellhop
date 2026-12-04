using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// The jobs list, QueryJobsAsync: newest first from a cursor, page by page, filtered by every criterion it takes, and
/// matching what the store holds.
/// </summary>
public abstract class QueryJobsConformance : StoreConformance
{
    /// <summary>Jobs are read newest first.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task Jobs_AreReadNewestFirst() =>
        QueryCheckAsync(QueryJobsChecks.ReadsNewestFirstAsync);

    /// <summary>A page starts after its cursor, whether or not the cursor is a stored id.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task APage_StartsAfterItsCursor_WhetherOrNotTheCursorIsAStoredId() =>
        QueryCheckAsync(QueryJobsChecks.StartsAfterTheCursor_WhetherOrNotItIsAStoredIdAsync);

    /// <summary>Pages of every size return each job once, in order.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task PagesOfEverySize_ReturnEachJobOnce_InOrder() =>
        QueryCheckAsync(QueryJobsChecks.PagesOfEverySize_ReturnEachJobOnce_InOrderAsync);

    /// <summary>Each state, Unroutable and Awaiting included, reads exactly the jobs in it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task EachState_UnroutableAndAwaitingIncluded_ReadsExactlyTheJobsInIt() =>
        QueryCheckAsync(QueryJobsChecks.EachState_ReadsExactlyTheJobsInItAsync);

    /// <summary>Names match any of them exactly, and queue matches exactly.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task Names_MatchAnyOfThemExactly_AndQueue_MatchesExactly() =>
        QueryCheckAsync(QueryJobsChecks.Names_MatchAnyOfThem_Exactly_AndQueue_MatchesExactlyAsync);

    /// <summary>Tag matches the jobs filed under it in the tag index.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task Tag_MatchesTheJobsFiledUnderItInTheTagIndex() =>
        QueryCheckAsync(QueryJobsChecks.Tag_MatchesTheJobsFiledUnderItInTheTagIndexAsync);

    /// <summary>Correlation id matches the jobs filed under it in the correlation id index.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task CorrelationId_MatchesTheJobsFiledUnderItInTheCorrelationIdIndex() =>
        QueryCheckAsync(QueryJobsChecks.CorrelationId_MatchesTheJobsFiledUnderItInTheCorrelationIdIndexAsync);

    /// <summary>An index entry of no stored job matches nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task AnIndexEntryOfNoStoredJob_MatchesNothing() =>
        QueryCheckAsync(QueryJobsChecks.AnIndexEntryOfNoStoredJob_MatchesNothingAsync);

    /// <summary>Parent id matches the jobs it created.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task ParentId_MatchesTheJobsItCreated() =>
        QueryCheckAsync(QueryJobsChecks.ParentId_MatchesTheJobsItCreatedAsync);

    /// <summary>Created range includes its start, and excludes its end.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task CreatedRange_IncludesItsStart_AndExcludesItsEnd() =>
        QueryCheckAsync(QueryJobsChecks.CreatedRange_IncludesItsStart_AndExcludesItsEndAsync);

    /// <summary>Every criterion given must match.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task EveryCriterionGiven_MustMatch() =>
        QueryCheckAsync(QueryJobsChecks.EveryCriterionGiven_MustMatchAsync);

    /// <summary>A query matching nothing reads an empty page.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task AQueryMatchingNothing_ReadsAnEmptyPage() =>
        QueryCheckAsync(QueryJobsChecks.AQueryMatchingNothing_ReadsAnEmptyPageAsync);

    /// <summary>Each summary holds what get job reads.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task EachSummary_HoldsWhatGetJobReads() =>
        QueryCheckAsync(QueryJobsChecks.EachSummary_HoldsWhatGetJobReadsAsync);

    /// <summary>
    /// Each summary holds the job's latest progress, read with or without criteria and through the tag and correlation id
    /// indexes, and none for a job that never reported any.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "REQ-308")]
    public Task EachSummary_HoldsTheJobsLatestProgress_ReadByCriteriaOrThroughAnIndex_AndNullWithout() =>
        QueryCheckAsync(QueryJobsChecks.EachSummary_HoldsTheJobsLatestProgress_ReadByCriteriaOrThroughAnIndex_AndNullWithoutAsync);

    /// <summary>Null arguments, and a cancelled token are refused.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    public Task NullArguments_AndACancelledToken_AreRefused() =>
        QueryCheckAsync(QueryJobsChecks.NullArguments_AndACancelledToken_AreRefusedAsync);

    /// <summary>
    /// For a generated set of jobs, each single criterion reads, page by page, exactly the jobs the store's own data
    /// says match it, in descending id order.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task ForGeneratedJobs_EachCriterion_ReadsTheJobsTheStoresDataMatches() =>
        RandomCases.ForAllAsync(RandomRunCount, random => QueryCheckAsync(s => QueryJobsChecks.EachCriterion_ReadsTheJobsTheStoresDataMatchesAsync(s, random)));
}
