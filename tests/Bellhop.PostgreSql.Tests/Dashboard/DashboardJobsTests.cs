using Bellhop.Dashboard.Tests.TestSupport;


namespace Bellhop.PostgreSql.Tests.Dashboard;

/// <summary>
/// The dashboard's jobs list and job detail on the PostgreSQL store, through the JSON API of a web application in a test
/// server, each check on a database of its own. The checks are shared with the in-memory store's tests
/// (<see cref="JobsApiChecks"/>).
/// </summary>
public sealed class DashboardJobsTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task EachState_UnroutableIncluded_ListsExactlyTheJobsInIt() =>
        RunAsync(JobsApiChecks.EachState_UnroutableIncluded_ListsExactlyTheJobsInItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task EachListedJob_IsSummarisedAsTheStoreHoldsIt() =>
        RunAsync(JobsApiChecks.EachListedJob_IsSummarisedAsTheStoreHoldsItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task Name_ListsExactlyTheJobsOfThatName_AndQueue_ExactlyTheJobsInIt() =>
        RunAsync(JobsApiChecks.Name_ListsExactlyTheJobsOfThatName_AndQueue_ExactlyTheJobsInItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task TheNameOrAnAliasOfARegisteredType_ListsTheJobsStoredUnderEachOfItsNames() =>
        RunAsync(JobsApiChecks.TheNameOrAnAliasOfARegisteredType_ListsTheJobsStoredUnderEachOfItsNamesAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task TagAndCorrelationId_ListExactlyTheJobsTheIndexReturnsForThem() =>
        RunAsync(JobsApiChecks.TagAndCorrelationId_ListExactlyTheJobsTheIndexReturnsForThemAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task TheTimeRange_ShowsAJobWhenItHoldsItsCreationTime_AtBothEdges() =>
        RunAsync(JobsApiChecks.TheTimeRange_ShowsAJobWhenItHoldsItsCreationTime_AtBothEdgesAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task AFilterMatchingNoJob_IsAnEmptyList_NotAnError() =>
        RunAsync(JobsApiChecks.AFilterMatchingNoJob_IsAnEmptyList_NotAnErrorAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task EveryFilterGiven_MustMatch() => RunAsync(JobsApiChecks.EveryFilterGiven_MustMatchAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public Task Paging_ListsEachJobOnce_NewestFirst_AndTheLastPageGivesNoNext() =>
        RunAsync(JobsApiChecks.Paging_ListsEachJobOnce_NewestFirst_AndTheLastPageGivesNoNextAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public Task ForGeneratedJobs_EachSingleFilter_ListsTheJobsTheStoresDataMatches() =>
        RandomCases.ForAllAsync(8, random => RunAsync(api => JobsApiChecks.ForGeneratedJobs_EachSingleFilter_ListsTheJobsTheStoresDataMatchesAsync(api, random)));

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "NFR-41")]
    public Task TheDetail_ShowsThePayloadTimelineAttemptsParametersTraceParentAndChildren() =>
        RunAsync(JobsApiChecks.TheDetail_ShowsThePayloadTimelineAttemptsParametersTraceParentAndChildrenAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task AnAttemptEndedByLeaseExpiry_IsInterrupted_DistinctFromOneThatFailed() =>
        RunAsync(JobsApiChecks.AnAttemptEndedByLeaseExpiry_IsInterrupted_DistinctFromOneThatFailedAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgain() =>
        RunAsync(JobsApiChecks.AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgainAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task AJobWithoutParametersParentChildrenOrTrace_ShowsTheRest() =>
        RunAsync(JobsApiChecks.AJobWithoutParametersParentChildrenOrTrace_ShowsTheRestAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task FiftyChildrenAreListed_AndTheFiftyFirstOnlySaysMoreFollow() =>
        RunAsync(JobsApiChecks.FiftyChildrenAreListed_AndTheFiftyFirstOnlySaysMoreFollowAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task AnUnknownMalformedOrDeletedId_Is404WithTheSameDetail() =>
        RunAsync(JobsApiChecks.AnUnknownMalformedOrDeletedId_Is404WithTheSameDetailAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-37")]
    public Task TheDetail_ShowsEveryAttemptsLogLinesInOrder_TheTruncationMark_AndTheLatestProgress() =>
        RunAsync(JobsApiChecks.TheDetail_ShowsEveryAttemptsLogLinesInOrder_TheTruncationMark_AndTheLatestProgressAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-37")]
    public Task AJobWithoutLogOrProgress_ShowsNoProgress_AndAnEmptyUntruncatedLog() =>
        RunAsync(JobsApiChecks.AJobWithoutLogOrProgress_ShowsNoProgress_AndAnEmptyUntruncatedLogAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-37")]
    public Task AProgressWithoutAMessage_ShowsANullMessage_AndEachFractionExactly() =>
        RunAsync(JobsApiChecks.AProgressWithoutAMessage_ShowsANullMessage_AndEachFractionExactlyAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task EverySummary_ShowsOnlyTheProgressFraction_AndNullWithout_WhileTheDetailShowsItsWholeReportOnce() =>
        RunAsync(JobsApiChecks.EverySummary_ShowsOnlyTheProgressFraction_AndNullWithout_WhileTheDetailShowsItsWholeReportOnceAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task TheJobStream_OfAnUnknownMalformedOrDeletedId_AnswersExactlyAsTheDetail_BeforeAnyStreamByte() =>
        RunAsync(JobsApiChecks.TheJobStream_OfAnUnknownMalformedOrDeletedId_AnswersExactlyAsTheDetail_BeforeAnyStreamByteAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-37")]
    public Task TheJobStream_SendsTheJobThenEveryLine_ThenOnlyWhatChanged_AndEndsWhenTheJobIsDeleted() =>
        RunAsync(JobsApiChecks.TheJobStream_SendsTheJobThenEveryLine_ThenOnlyWhatChanged_AndEndsWhenTheJobIsDeletedAsync);

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-37")]
    public Task TheDetail_ShowsEachJobsConditionParentAndBatch_AndNoJobItIsNotRelatedTo() =>
        RunAsync(JobsApiChecks.TheDetail_ShowsEachJobsConditionParentAndBatch_AndNoJobItIsNotRelatedToAsync);

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-37")]
    public Task TheJobStream_ResendsTheJob_WhenItsParentAChildOrItsBatchChangesState() =>
        RunAsync(JobsApiChecks.TheJobStream_ResendsTheJob_WhenItsParentAChildOrItsBatchChangesStateAsync);

    private Task RunAsync(Func<JobsApi, Task> check) => PostgresJobsApi.RunAsync(server, check);
}
