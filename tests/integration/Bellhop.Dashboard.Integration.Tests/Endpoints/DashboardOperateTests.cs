using Bellhop.Dashboard.Endpoints;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The recurring, dead letters and queues pages' JSON API over the in-memory store: each field of the lists and each
/// action with its rejections. The checks are shared with the PostgreSQL store's tests, see <see cref="OperateApiChecks"/>.
/// </summary>
public sealed class DashboardOperateTests
{
    public static TheoryData<string> Selectors => [.. OperateApiChecks.Selectors];

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "TECH-92")]
    public Task TheRecurringList_ShowsEachJobDefinedInCodeAndAtRuntime_AsStored_WithItsNextRunsInItsZone() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.TheList_ShowsEachJobDefinedInCodeAndAtRuntime_AsStored_WithItsNextRunsInItsZoneAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-231")]
    public Task LastOutcome_IsEachKindAsTheStoreRecordedIt() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.LastOutcome_IsEachKindAsTheStoreRecordedItAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    public Task NextRuns_OfALocalJob_FollowTheDaylightSavingRules_InTheZonesOffset() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.NextRuns_OfALocalJob_FollowTheDaylightSavingRules_InTheZonesOffsetAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-226")]
    public Task Trigger_CreatesAnOccurrenceAtOnce_DecidedByTheOverlapPolicy_AndLeavesNextRunAt() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.Trigger_CreatesAnOccurrenceAtOnce_DecidedByTheOverlapPolicy_AndLeavesNextRunAtAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "REQ-215")]
    public Task Pause_MarksItPaused_SkipsItsWaitingOccurrences_AndNoneComesOnSchedule_ThenResume() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.Pause_MarksItPaused_SkipsItsWaitingOccurrences_AndNoneComesOnSchedule_ThenResumeAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-227")]
    public Task Edit_OfARuntimeJob_StoresTheNewSchedule_RunningFromNow_AndKeepsPayloadAndPolicies() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.Edit_OfARuntimeJob_StoresTheNewSchedule_RunningFromNow_AndKeepsPayloadAndPoliciesAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "REQ-212")]
    public Task Edit_OfACodeJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInCodeWhenNot_StoringNothing() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.Edit_OfACodeJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInCodeWhenNot_StoringNothingAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    public Task Edit_OfAConfigurationJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInConfigurationWhenNot_StoringNothing() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.Edit_OfAConfigurationJob_IsStoredWhenMarkedAllowRuntimeOverride_And409DefinedInConfigurationWhenNot_StoringNothingAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-226")]
    public Task PauseResumeAndTrigger_OfAConfigurationJobNotMarkedAllowRuntimeOverride_AreAllowed() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.PauseResumeAndTrigger_OfAConfigurationJobNotMarkedAllowRuntimeOverride_AreAllowedAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "INV-209")]
    public Task TheRecurringList_ShowsAConfigurationJobAsEditable_OnlyWhenMarkedAllowRuntimeOverrideAndNotOrphaned() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.TheList_ShowsAConfigurationJobAsEditable_OnlyWhenMarkedAllowRuntimeOverrideAndNotOrphanedAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-209")]
    public Task Edit_WithAnInvalidScheduleOrZone_Is400SayingWhatIsWrong_AndStoresNothing() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.Edit_WithAnInvalidScheduleOrZone_Is400SayingWhatIsWrong_AndStoresNothingAsync);

    [Fact]
    [Trait("Req", "REQ-310")]
    public Task EachRecurringAction_ForANameNotStored_Is404WithoutQuotingIt_AndChangesNothing() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.EachRecurringAction_ForANameNotStored_Is404WithoutQuotingIt_AndChangesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-311")]
    public Task TheDeadLettersList_ListsExactlyTheDeadLetteredJobs() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.TheDeadLettersList_ListsExactlyTheDeadLetteredJobsAsync);

    [Theory]
    [MemberData(nameof(Selectors))]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-32")]
    public Task BulkRequeue_RequeuesExactlyTheMatchingDeadLetters_AtAttemptZeroWithTheRequestCleared_AndCountsThem(string selector) =>
        MemoryOperateApi.RunAsync(api =>
            OperateApiChecks.BulkRequeue_RequeuesExactlyTheMatchingDeadLetters_AtAttemptZeroWithTheRequestCleared_AndCountsThemAsync(api, selector));

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-129")]
    public Task BulkRequeue_SkipsADeadLetterWhoseUniqueKeyAnotherActiveJobHolds_NeverEnqueuingIt() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.BulkRequeue_SkipsADeadLetterWhoseUniqueKeyAnotherActiveJobHolds_NeverEnqueuingItAsync);

    [Fact]
    [Trait("Req", "REQ-311")]
    public Task BulkRequeue_WithNoCriterion_Is400_AndChangesNothing() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.BulkRequeue_WithNoCriterion_Is400_AndChangesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-315")]
    public Task EachQueue_ShowsItsEnqueuedJobsAsItsDepth_AndAPausedQueueWithNoJobsIsListed() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.EachQueue_ShowsItsEnqueuedJobsAsItsDepth_AndAPausedQueueWithNoJobsIsListedAsync);

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    [Trait("Req", "INV-113")]
    public Task QueuePause_StopsItsClaimsWhileAWorkerRuns_AndResume_LetsThemBeClaimedAgain() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.QueuePause_StopsItsClaimsWhileAWorkerRuns_AndResume_LetsThemBeClaimedAgainAsync);

    [Fact]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    public Task EveryAction_ForAViewer_AndOnAReadOnlyDashboard_Is403_AndChangesNothing() =>
        MemoryOperateApi.RunAsync(OperateApiChecks.EveryAction_ForAViewer_AndOnAReadOnlyDashboard_Is403_AndChangesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    public async Task BulkRequeue_LooksAtNoMoreThanItsBoundPerRequest_AndSaysWhetherMoreMatch()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        for (var i = 0; i < DashboardDeadLetters.MaxJobsPerRequest; i++)
        {
            await OperateApiChecks.DeadLetterAsync(api, "exact", "default");
        }

        for (var i = 0; i <= DashboardDeadLetters.MaxJobsPerRequest; i++)
        {
            await OperateApiChecks.DeadLetterAsync(api, "one-more", "default");
        }

        var exact = await api.ActAsync("dead-letters/requeue", OperateApiChecks.Body(("name", "exact")));
        var bounded = await api.ActAsync("dead-letters/requeue", OperateApiChecks.Body(("name", "one-more")));
        var rest = await api.ActAsync("dead-letters/requeue", OperateApiChecks.Body(("name", "one-more")));

        (exact.GetProperty("requeued").GetInt32(), exact.GetProperty("more").GetBoolean())
            .Should().Be((DashboardDeadLetters.MaxJobsPerRequest, false), "exactly the bound's matches leave none");
        (bounded.GetProperty("requeued").GetInt32(), bounded.GetProperty("more").GetBoolean())
            .Should().Be((DashboardDeadLetters.MaxJobsPerRequest, true), "one match is left past the bound");
        (rest.GetProperty("requeued").GetInt32(), rest.GetProperty("more").GetBoolean()).Should().Be((1, false), "running it again goes on with the rest");
    }
}
