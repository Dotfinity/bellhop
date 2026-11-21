namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's jobs-list read, which the dashboard's jobs list pages through, each check on a database of its
/// own. The checks are shared with the in-memory store's tests (<see cref="QueryJobsChecks"/>).
/// </summary>
public sealed class QueryJobsStoreTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task Jobs_AreReadNewestFirst() => RunAsync(QueryJobsChecks.ReadsNewestFirstAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task APage_StartsAfterItsCursor_WhetherOrNotTheCursorIsAStoredId() =>
        RunAsync(QueryJobsChecks.StartsAfterTheCursor_WhetherOrNotItIsAStoredIdAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task PagesOfEverySize_ReturnEachJobOnce_InOrder() => RunAsync(QueryJobsChecks.PagesOfEverySize_ReturnEachJobOnce_InOrderAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task EachState_UnroutableAndAwaitingIncluded_ReadsExactlyTheJobsInIt() =>
        RunAsync(QueryJobsChecks.EachState_ReadsExactlyTheJobsInItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task Names_MatchAnyOfThemExactly_AndQueue_MatchesExactly() =>
        RunAsync(QueryJobsChecks.Names_MatchAnyOfThem_Exactly_AndQueue_MatchesExactlyAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task Tag_MatchesTheJobsFiledUnderItInTheTagIndex() => RunAsync(QueryJobsChecks.Tag_MatchesTheJobsFiledUnderItInTheTagIndexAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task CorrelationId_MatchesTheJobsFiledUnderItInTheCorrelationIdIndex() =>
        RunAsync(QueryJobsChecks.CorrelationId_MatchesTheJobsFiledUnderItInTheCorrelationIdIndexAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task AnIndexEntryOfNoStoredJob_MatchesNothing() => RunAsync(QueryJobsChecks.AnIndexEntryOfNoStoredJob_MatchesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task ParentId_MatchesTheJobsItCreated() => RunAsync(QueryJobsChecks.ParentId_MatchesTheJobsItCreatedAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task CreatedRange_IncludesItsStart_AndExcludesItsEnd() => RunAsync(QueryJobsChecks.CreatedRange_IncludesItsStart_AndExcludesItsEndAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task EveryCriterionGiven_MustMatch() => RunAsync(QueryJobsChecks.EveryCriterionGiven_MustMatchAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task AQueryMatchingNothing_ReadsAnEmptyPage() => RunAsync(QueryJobsChecks.AQueryMatchingNothing_ReadsAnEmptyPageAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task EachJob_IsReadAsGetJobReadsIt() => RunAsync(QueryJobsChecks.EachJob_IsReadAsGetJobReadsItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task NullArguments_AndACancelledToken_AreRefused() => RunAsync(QueryJobsChecks.NullArguments_AndACancelledToken_AreRefusedAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task ForGeneratedJobs_EachCriterion_ReadsTheJobsTheStoresDataMatches() =>
        RandomCases.ForAllAsync(8, random => RunAsync(s => QueryJobsChecks.EachCriterion_ReadsTheJobsTheStoresDataMatchesAsync(s, random)));

    private async Task RunAsync(Func<QueryStore, Task> check)
    {
        await using var store = await PostgresQueryStore.CreateAsync(server);
        await check(store);
    }
}
