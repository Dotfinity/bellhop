using Bellhop.Storage.Conformance.Jobs;
using static Bellhop.Storage.Conformance.Checks.TagSummaryStoreChecks;

namespace Bellhop.Storage.Conformance.Operations;

/// <summary>
/// The tags in use and their counts, as the dashboard's tags page reads them: each tag with an entry in the secondary
/// index listed with its jobs, succeeded and dead-lettered counted apart and read when the call is made, per namespace;
/// pages by the store's own cursor giving each tag in use exactly once.
/// </summary>
public abstract class TagSummaryConformance : StoreConformance
{
    /// <summary>
    /// Each tag counts every job carrying it, and of those only the succeeded ones as succeeded and only the dead-lettered
    /// ones as dead-lettered, whatever the other jobs' states; a job with two tags counts for each; a "key:value" tag is
    /// listed as the one tag it is; the count of jobs is the tag's entries in the index.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-31")]
    public Task EachTag_CountsItsJobs_AndOnlyTheSucceededAndTheDeadLetteredByOutcome() =>
        ContinuationCheckAsync(EachTag_CountsItsJobs_AndOnlyTheSucceededAndTheDeadLetteredByOutcomeAsync);

    /// <summary>
    /// A tag a running handler adds is listed with its job at once, and the counts follow the job's state as it is
    /// dead-lettered, requeued and succeeds, as counts read when the call is made do.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-31")]
    public Task ATagAddedByARunningHandler_IsListedWithItsJob_AndTheCountsFollowTheJobsState() =>
        ContinuationCheckAsync(ATagAddedByARunningHandler_IsListedWithItsJob_AndTheCountsFollowTheJobsStateAsync);

    /// <summary>
    /// Paging through by each page's cursor gives every tag in use exactly once, tags differing only in case or accents
    /// apart, in the same order whatever the page size; every page but the last is full and only the last has no cursor.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-31")]
    public Task PagingThroughByNext_ReturnsEveryTagOnce_InOneOrder_WhateverThePageSize() =>
        ContinuationCheckAsync(PagingThroughByNext_ReturnsEveryTagOnce_InOneOrder_WhateverThePageSizeAsync);

    /// <summary>
    /// A cursor whose tag went out of use before the next page is read still leads to the rest: each tag in use the whole
    /// time is read once, and the gone tag not again.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-31")]
    public Task ACursorWhoseTagWentOutOfUse_StillLeadsToTheRest_EachTagInUseThroughoutOnce() =>
        ContinuationCheckAsync(ACursorWhoseTagWentOutOfUse_StillLeadsToTheRest_EachTagInUseThroughoutOnceAsync);

    /// <summary>
    /// A tag is listed only while it has an entry: retention, deleting its jobs and removing its last index entry unlist
    /// it, an entry added through the index lists it, and the counts of the tags left follow.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-31")]
    public Task ATagIsListed_OnlyWhileItHasAnEntry_SoDeletionRetentionAndRemovalUnlistIt() =>
        ContinuationCheckAsync(ATagIsListed_OnlyWhileItHasAnEntry_SoDeletionRetentionAndRemovalUnlistItAsync);

    /// <summary>A tag of namespace A is not listed in B, and B counts only its own jobs of a tag both use.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ATagOfA_IsNotListedInB_AndBCountsOnlyItsOwnJobsOfASharedTag(string a, string b) =>
        StoreCheckAsync(
            async s => await ATagOfA_IsNotListedInB_AndBCountsOnlyItsOwnJobsOfASharedTagAsync(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct)),
            StoreCapabilities.Namespaces);

    /// <summary>A null page and a cancelled call are refused with the documented exception, and change nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-31")]
    public Task InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException() =>
        StoreCheckAsync(s => InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedExceptionAsync(s.Store));
}
