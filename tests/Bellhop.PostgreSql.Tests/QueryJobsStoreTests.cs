using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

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
    public Task EachSummary_HoldsWhatGetJobReads() => RunAsync(QueryJobsChecks.EachSummary_HoldsWhatGetJobReadsAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task EachSummary_HoldsTheJobsLatestProgress_ReadByCriteriaOrThroughAnIndex_AndNullWithout() =>
        RunAsync(QueryJobsChecks.EachSummary_HoldsTheJobsLatestProgress_ReadByCriteriaOrThroughAnIndex_AndNullWithoutAsync);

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

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public async Task TheListRead_ReadsNoPayloadOrParameters_SoALoginThatMayNotReadThemStillListsEveryJob()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var s = await PostgresQueryStore.CreateAsync(server);
        var parent = await s.CreateAsync(JobState.Succeeded, parameters: new Dictionary<string, string> { ["step"] = "2" });
        var child = await s.CreateAsync(parentId: parent);
        await s.Store.AddAsync(child, IJobIndex.TagIndex, "vip", ct);
        await s.Store.AddAsync(child, IJobIndex.CorrelationIdIndex, "order-7", ct);

        // The server refuses a statement that reads a column the login has no SELECT on, so what the list reads is exact.
        var role = $"summary_{Guid.NewGuid():N}"[..24];
        await s.Db.ExecuteAsync(
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{SecretScan.CanaryPassword}';
            GRANT CONNECT ON DATABASE {s.Db.Name} TO {role};
            GRANT USAGE ON SCHEMA bellhop TO {role};
            GRANT SELECT ON ALL TABLES IN SCHEMA bellhop TO {role};
            REVOKE SELECT ON bellhop.jobs FROM {role};
            DO $$
            BEGIN
                EXECUTE (
                    SELECT format('GRANT SELECT (%s) ON bellhop.jobs TO {role}', string_agg(quote_ident(column_name), ', '))
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND table_name = 'jobs' AND column_name NOT IN ('payload', 'parameters'));
            END
            $$;
            """);
        try
        {
            await using var withheld = new PostgreSqlJobStore(
                StatementStatistics.ConnectionStringOf(s.Db, role), new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);

            var all = await withheld.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct);
            var matched = await withheld.QueryJobsAsync(
                new JobQuery(JobState.Enqueued, ["PlainJob"], "default", "vip", "order-7", parent, JobNode.Start, JobNode.Start.AddDays(1)),
                new JobIndexPage(JobIndexPage.MaxSize),
                ct);
            var detail = () => withheld.GetJobAsync(parent, ct);

            all.Select(j => j.Id).Should().Equal(child, parent);
            matched.Select(j => j.Id).Should().Equal([child], "every criterion is read without the payload or parameters too");
            (await detail.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(
                PostgresErrorCodes.InsufficientPrivilege, "the login may not read a job's payload, which GetJobAsync reads");
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(s.Db, role);
        }
    }

    private async Task RunAsync(Func<QueryStore, Task> check)
    {
        await using var store = await PostgresQueryStore.CreateAsync(server);
        await check(store);
    }
}
