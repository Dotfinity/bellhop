using Bellhop.Dashboard.Tests.TestSupport;


namespace Bellhop.PostgreSql.Tests.Dashboard;

/// <summary>
/// The recurring, dead letters and queues pages' JSON API on the PostgreSQL store, through a web application in a test
/// server, each check on a database of its own. The checks are shared with the in-memory store's tests
/// (<see cref="OperateApiChecks"/>).
/// </summary>
public sealed class DashboardOperateTests(PostgresServer server)
{
    public static TheoryData<string> Selectors => [.. OperateApiChecks.Selectors];

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "TECH-37")]
    public Task TheRecurringList_ShowsEachJobDefinedInCodeAndAtRuntime_AsStored_WithItsNextRunsInItsZone() =>
        RunAsync(OperateApiChecks.TheList_ShowsEachJobDefinedInCodeAndAtRuntime_AsStored_WithItsNextRunsInItsZoneAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "TECH-37")]
    public Task LastOutcome_IsEachKindAsTheStoreRecordedIt() => RunAsync(OperateApiChecks.LastOutcome_IsEachKindAsTheStoreRecordedItAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    [Trait("Req", "TECH-37")]
    public Task NextRuns_OfALocalJob_FollowTheDaylightSavingRules_InTheZonesOffset() =>
        RunAsync(OperateApiChecks.NextRuns_OfALocalJob_FollowTheDaylightSavingRules_InTheZonesOffsetAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "TECH-37")]
    public Task Trigger_CreatesAnOccurrenceAtOnce_DecidedByTheOverlapPolicy_AndLeavesNextRunAt() =>
        RunAsync(OperateApiChecks.Trigger_CreatesAnOccurrenceAtOnce_DecidedByTheOverlapPolicy_AndLeavesNextRunAtAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "REQ-215")]
    [Trait("Req", "TECH-37")]
    public Task Pause_MarksItPaused_SkipsItsWaitingOccurrences_AndNoneComesOnSchedule_ThenResume() =>
        RunAsync(OperateApiChecks.Pause_MarksItPaused_SkipsItsWaitingOccurrences_AndNoneComesOnSchedule_ThenResumeAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-227")]
    [Trait("Req", "TECH-37")]
    public Task Edit_OfARuntimeJob_StoresTheNewSchedule_RunningFromNow_AndKeepsPayloadAndPolicies() =>
        RunAsync(OperateApiChecks.Edit_OfARuntimeJob_StoresTheNewSchedule_RunningFromNow_AndKeepsPayloadAndPoliciesAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "TECH-37")]
    public Task Edit_OfACodeJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInCodeWhenNot_StoringNothing() =>
        RunAsync(OperateApiChecks.Edit_OfACodeJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInCodeWhenNot_StoringNothingAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "TECH-37")]
    public Task Edit_OfAConfigurationJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInConfigurationWhenNot_StoringNothing() =>
        RunAsync(OperateApiChecks.Edit_OfAConfigurationJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInConfigurationWhenNot_StoringNothingAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "TECH-37")]
    public Task PauseResumeAndTrigger_OfAConfigurationJobNotMarkedAllowRuntimeOverride_AreAllowed() =>
        RunAsync(OperateApiChecks.PauseResumeAndTrigger_OfAConfigurationJobNotMarkedAllowRuntimeOverride_AreAllowedAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "TECH-37")]
    public Task TheRecurringList_ShowsAConfigurationJobAsEditable_OnlyWhenMarkedAllowRuntimeOverrideAndNotOrphaned() =>
        RunAsync(OperateApiChecks.TheList_ShowsAConfigurationJobAsEditable_OnlyWhenMarkedAllowRuntimeOverrideAndNotOrphanedAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "TECH-37")]
    public Task Edit_WithAnInvalidScheduleOrZone_Is400SayingWhatIsWrong_AndStoresNothing() =>
        RunAsync(OperateApiChecks.Edit_WithAnInvalidScheduleOrZone_Is400SayingWhatIsWrong_AndStoresNothingAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "TECH-37")]
    public Task EachRecurringAction_ForANameNotStored_Is404WithoutQuotingIt_AndChangesNothing() =>
        RunAsync(OperateApiChecks.EachRecurringAction_ForANameNotStored_Is404WithoutQuotingIt_AndChangesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "TECH-37")]
    public Task TheDeadLettersList_ListsExactlyTheDeadLetteredJobs() => RunAsync(OperateApiChecks.TheDeadLettersList_ListsExactlyTheDeadLetteredJobsAsync);

    [Theory]
    [MemberData(nameof(Selectors))]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-37")]
    public Task BulkRequeue_RequeuesExactlyTheMatchingDeadLetters_AtAttemptZeroWithTheRequestCleared_AndCountsThem(string selector) =>
        RunAsync(api => OperateApiChecks.BulkRequeue_RequeuesExactlyTheMatchingDeadLetters_AtAttemptZeroWithTheRequestCleared_AndCountsThemAsync(api, selector));

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "TECH-37")]
    public Task BulkRequeue_SkipsADeadLetterWhoseUniqueKeyAnotherActiveJobHolds_NeverEnqueuingIt() =>
        RunAsync(OperateApiChecks.BulkRequeue_SkipsADeadLetterWhoseUniqueKeyAnotherActiveJobHolds_NeverEnqueuingItAsync);

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "TECH-37")]
    public Task BulkRequeue_WithNoCriterion_Is400_AndChangesNothing() => RunAsync(OperateApiChecks.BulkRequeue_WithNoCriterion_Is400_AndChangesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-37")]
    public Task EachQueue_ShowsItsEnqueuedJobsAsItsDepth_AndAPausedQueueWithNoJobsIsListed() =>
        RunAsync(OperateApiChecks.EachQueue_ShowsItsEnqueuedJobsAsItsDepth_AndAPausedQueueWithNoJobsIsListedAsync);

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "INV-113")]
    [Trait("Req", "TECH-37")]
    public Task QueuePause_StopsItsClaimsWhileAWorkerRuns_AndResume_LetsThemBeClaimedAgain() =>
        RunAsync(OperateApiChecks.QueuePause_StopsItsClaimsWhileAWorkerRuns_AndResume_LetsThemBeClaimedAgainAsync);

    [Fact]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "TECH-37")]
    public Task EveryAction_ForAViewer_AndOnAReadOnlyDashboard_Is403_AndChangesNothing() =>
        RunAsync(OperateApiChecks.EveryAction_ForAViewer_AndOnAReadOnlyDashboard_Is403_AndChangesNothingAsync);

    private Task RunAsync(Func<OperateApi, Task> check) => PostgresOperateApi.RunAsync(server, check);
}
