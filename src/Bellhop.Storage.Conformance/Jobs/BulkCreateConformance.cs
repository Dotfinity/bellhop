using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Bulk create, CreateJobsAsync: one call stores all its jobs or none, in the order of its list, each under its unique
/// key policy, however many there are.
/// </summary>
public abstract class BulkCreateConformance : StoreConformance
{
    private static Func<Task<long>> CountJobs(ConformanceStore store) => async () => (await store.ReadAllJobsAsync(Ct)).Count;

    /// <summary>Every job of the call is stored enqueued with its settings and Created transition, in the list's order.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    public Task EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrder() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrderAsync(s.Store, CountJobs(s)));

    /// <summary>Equal-priority jobs of one call are claimed in the list's order, between the jobs enqueued before and after.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "INV-111")]
    public Task EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfter() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfterAsync(s.Store));

    /// <summary>An empty call answers no creations, and stores nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    public Task AnEmptyCall_AnswersNoCreations_AndStoresNothing() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.AnEmptyCall_AnswersNoCreations_AndStoresNothingAsync(s.Store, CountJobs(s)));

    /// <summary>A call the contract forbids is refused, naming the job, and stores nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    public Task ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothing() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothingAsync(s.Store, CountJobs(s)));

    /// <summary>A held key under error fails the whole call, naming the first such job and its holder, and changes nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-152")]
    public Task AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothing() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothingAsync(s.Store, CountJobs(s)));

    /// <summary>A held key under ignore or replace schedule answers its holder, and the rest of the call is stored.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-150")]
    public Task AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStored() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStoredAsync(s.Store, CountJobs(s)));

    /// <summary>A call with a cancelled token is cancelled, and stores nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    public Task ACallWithACancelledToken_IsCancelled_AndStoresNothing() =>
        StoreCheckAsync(s => BulkCreateStoreChecks.ACallWithACancelledToken_IsCancelled_AndStoresNothingAsync(s.Store, CountJobs(s)));

    /// <summary>
    /// A call of <paramref name="count"/> jobs is stored whole, and each result is its own job's id, checked on a sample.
    /// Their retry delays differ in number, so a store that packs them per job is checked to unpack each job's own.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-102")]
    [InlineData(1)]
    [InlineData(5_000)]
    public Task ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsId(int count) =>
        StoreCheckAsync(s => BulkCreateStoreChecks.ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsIdAsync(s.Store, CountJobs(s), count));
}
