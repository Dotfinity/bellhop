using Bellhop.Storage.Conformance.Jobs;
using static Bellhop.Storage.Conformance.Checks.RecurringHistoryStoreChecks;

namespace Bellhop.Storage.Conformance.Recurring;

/// <summary>
/// A recurring job's latest occurrences with what their jobs did: the newest of one name, newest first by id and at most
/// the count asked for, each as <see cref="IJobStore.GetOccurrencesAsync"/> gives it, with its job's state and the start
/// and end of the job's latest attempt; no other name's or namespace's occurrences, and nothing changed by the read.
/// </summary>
/// <remarks>The checks need a store that keeps occurrences; one that keeps none skips them.</remarks>
public abstract class RecurringHistoryConformance : StoreConformance
{
    /// <summary>
    /// Of 60 occurrences the newest 50 are read newest first by id and the 10 oldest are not; a count above the number
    /// read gives them all, one gives the newest, and another job's 7 are read whole.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-31")]
    public Task TheRead_GivesTheNewestOccurrencesNewestFirst_AtMostMaxCount() =>
        StoreCheckAsync(s => TheRead_GivesTheNewestOccurrencesNewestFirst_AtMostMaxCountAsync(s.Store));

    /// <summary>
    /// Occurrences started, skipped for each reason and waiting each read exactly as GetOccurrencesAsync gives them: a
    /// started one with its job's state and the start and end of its latest attempt as the job's history records them, a
    /// retried job's last attempt rather than its first, and no state or times once its job is deleted.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-31")]
    public Task EachOccurrence_ReadsAsGetOccurrencesGivesIt_WithItsJobsStateAndLatestAttempt() =>
        StoreCheckAsync(s => EachOccurrence_ReadsAsGetOccurrencesGivesIt_WithItsJobsStateAndLatestAttemptAsync(s, s.TimeResolution));

    /// <summary>The read changes no occurrence, job, history, recurring job or last outcome.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-31")]
    public Task TheRead_ChangesNothing() =>
        StoreCheckAsync(TheRead_ChangesNothingAsync);

    /// <summary>
    /// A name's read holds none of another name's occurrences, a removed job's occurrences are still read, and a name never
    /// stored, or one close to a stored name, reads as its occurrences are.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-31")]
    public Task EachNamesRead_HoldsOnlyItsOwnOccurrences_AndANameNotStoredReadsAsItsOccurrences() =>
        StoreCheckAsync(s => EachNamesRead_HoldsOnlyItsOwnOccurrences_AndANameNotStoredReadsAsItsOccurrencesAsync(s.Store));

    /// <summary>A null name, a count below one and a cancelled call are refused with the documented exception, and change nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-31")]
    public Task InvalidArguments_AndACancelledCall_AreRefusedWithTheDocumentedException_AndChangeNothing() =>
        StoreCheckAsync(InvalidArguments_AndACancelledCall_AreRefusedWithTheDocumentedException_AndChangeNothingAsync);

    /// <summary>Occurrences of namespace A are not read in B, and B reads its own of the same name.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task OccurrencesOfA_AreNotReadInB_AndBReadsItsOwn(string a, string b) =>
        StoreCheckAsync(
            async s => await OccurrencesOfA_AreNotReadInB_AndBReadsItsOwnAsync(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct)),
            StoreCapabilities.Namespaces);
}
