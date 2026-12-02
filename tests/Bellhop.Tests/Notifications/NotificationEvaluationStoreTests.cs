using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;
using static Bellhop.Storage.Conformance.Checks.NotificationConditionStoreChecks;
using static Bellhop.Storage.Conformance.Checks.NotificationEvaluationStoreChecks;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's evaluation of notification rules, on a manual clock these tests move exactly. The checks are
/// shared with the PostgreSQL store (<see cref="NotificationEvaluationStoreChecks"/>,
/// <see cref="NotificationConditionStoreChecks"/>); here also what only this store can show: the exact edges of every
/// duration a rule reads, and failure rates counted over the jobs' histories, before the first evaluation too.
/// </summary>
public sealed class NotificationEvaluationStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public Task TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_Once() =>
        NotificationEvaluationStoreChecks.TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_OnceAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStarts() =>
        NotificationEvaluationStoreChecks.EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStartsAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNot() =>
        NotificationEvaluationStoreChecks.AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNotAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAway() =>
        NotificationEvaluationStoreChecks.ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAwayAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDelivered() =>
        NotificationEvaluationStoreChecks.ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDeliveredAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDelivered() =>
        NotificationEvaluationStoreChecks.ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDeliveredAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeither() =>
        NotificationEvaluationStoreChecks.AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeitherAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothing() =>
        NotificationEvaluationStoreChecks.AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgain() =>
        NotificationEvaluationStoreChecks.AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgainAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public Task TwoRulesWatchingTheSameEvents_EachAlertEachEventOnce() =>
        NotificationEvaluationStoreChecks.TwoRulesWatchingTheSameEvents_EachAlertEachEventOnceAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public Task AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetter() =>
        NotificationEvaluationStoreChecks.AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetterAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlerted() =>
        NotificationEvaluationStoreChecks.AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlertedAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFull() =>
        NotificationEvaluationStoreChecks.MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFullAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-31")]
    public Task RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOther() =>
        NotificationEvaluationStoreChecks.RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOtherAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-31")]
    public Task AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThird() =>
        NotificationEvaluationStoreChecks.AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThirdAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgain() =>
        NotificationEvaluationStoreChecks.ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgainAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinished() =>
        NotificationEvaluationStoreChecks.EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinishedAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNot() =>
        NotificationEvaluationStoreChecks.AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNotAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNot() =>
        NotificationEvaluationStoreChecks.ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNotAsync(new MemoryEvaluationStore());

    [Theory]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    [InlineData(5)]
    [InlineData(2)]
    public Task ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNot(int nodeLostAfterMinutes) =>
        NotificationEvaluationStoreChecks.ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNotAsync(new MemoryEvaluationStore(), TimeSpan.FromMinutes(nodeLostAfterMinutes));

    [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNever() =>
        NotificationEvaluationStoreChecks.ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNeverAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    public Task EvaluationsThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        NotificationEvaluationStoreChecks.EvaluationsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public Task AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailures() =>
        NotificationConditionStoreChecks.AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailuresAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public Task FailuresOutsideTheWindow_DoNotCount() =>
        NotificationConditionStoreChecks.FailuresOutsideTheWindow_DoNotCountAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-31")]
    public Task AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNot() =>
        NotificationConditionStoreChecks.AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNotAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "TECH-31")]
    public Task AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHolds() =>
        NotificationConditionStoreChecks.AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHoldsAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailure() =>
        NotificationConditionStoreChecks.ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailureAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-31")]
    public Task MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCount() =>
        NotificationConditionStoreChecks.MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCountAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task AHolderBoundToOneNamespace_AlertsWhatHappensInAnother_WhileItsOwnReadsStillDoNotSeeIt() =>
        NotificationConditionStoreChecks.AHolderBoundToOneNamespace_AlertsWhatHappensInAnother_WhileItsOwnReadsStillDoNotSeeItAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothing() =>
        NotificationEvaluationStoreChecks.ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothingAsync(new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task AnEventWhoseDeliveryCannotBeCreated_IsNotMarked_SoALaterEvaluationAlertsIt()
    {
        var s = new MemoryEvaluationStore();
        s.Clock.Now = DateTimeOffset.MaxValue - TimeSpan.FromDays(10);
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters());
        var id = await DeadLetterAsync(s.Store);

        // Its cooldown would end past the latest representable time, so the delivery cannot be created.
        var tooLong = DeadLetters() with { Cooldown = NotificationRule.MaxDuration };
        await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(lease.Token, Evaluation(tooLong), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await s.DeliveriesAsync()).Should().BeEmpty();

        Subjects(await s.EvaluateAsync(lease, DeadLetters())).Should().Equal([id.Value], "the failed firing left job {0}'s dead-letter unmarked", id);
    }

    [Theory]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task AnOccurrenceStartedLate_IsAlertedOnlyWhenItsLatenessIsMoreThanTheTolerance_ToTheTick(int ticksPastTolerance, bool alerted)
    {
        var s = new MemoryEvaluationStore();
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        var read = await AddRecurringAsync(s.Store, Recurring("tardy", s.Clock.Now.AddMinutes(1)));
        s.Clock.Now = read.NextRunAt!.Value + late.Tolerance!.Value + TimeSpan.FromTicks(ticksPastTolerance);

        await WriteAsync(s.Store, RecurringJobWrite.Trigger(read, read.NextRunAt.Value.AddHours(1), null, [Occurrence("tardy", read.NextRunAt.Value)], null));

        Subjects(await s.EvaluateAsync(lease, late)).Should().Equal(alerted ? ["tardy"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ANextRunPastDue_FiresAsNotStartedOnlyWhenItIsMoreThanTheToleranceAgo_ToTheTick(int ticksPastTolerance, bool alerted)
    {
        var s = new MemoryEvaluationStore();
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        var due = s.Clock.Now.AddMinutes(1);
        await AddRecurringAsync(s.Store, Recurring("stuck", due));

        s.Clock.Now = due + late.Tolerance!.Value + TimeSpan.FromTicks(ticksPastTolerance);

        Subjects(await s.EvaluateAsync(lease, late)).Should().Equal(alerted ? ["stuck"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public async Task ANode_IsLostOnceExactlyNodeLostAfterHasPassedSinceItsHeartbeat_ToTheTick(int ticksFromNodeLostAfter, bool lost)
    {
        var s = new MemoryEvaluationStore();
        var lease = await s.LeaseAsync();
        var nodeLostAfter = TimeSpan.FromMinutes(5);
        await s.StartAsync(lease, LostNodes(), nodeLostAfter);
        await HeartbeatAsync(s.Store, "w1");
        var beat = s.Clock.Now;

        s.Clock.Now = beat + nodeLostAfter + TimeSpan.FromTicks(ticksFromNodeLostAfter);

        Subjects(await s.EvaluateAsync(lease, LostNodes(), nodeLostAfter: nodeLostAfter)).Should().Equal(lost ? ["w1"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task AThrottleKey_IsStarvedOnlyOnceItsJobHasWaitedMoreThanTheTolerance_ToTheTick(int ticksPastTolerance, bool starved)
    {
        var s = new MemoryEvaluationStore();
        var lease = await s.LeaseAsync();
        var rule = Starved(TimeSpan.FromMinutes(1));
        await ClaimAsync(s.Store, await CreateAsync(s.Store, Job(concurrencyKey: "k")));
        await CreateAsync(s.Store, Job(concurrencyKey: "k"));
        var enqueuedAt = s.Clock.Now;

        s.Clock.Now = enqueuedAt + rule.Tolerance!.Value + TimeSpan.FromTicks(ticksPastTolerance);

        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(starved ? ["k"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    public async Task AFailure_CountsTowardsTheRateOnlyWhileItIsLessThanTheWindowOld_ToTheTick(int ticksFromWindow, bool counted)
    {
        var s = new MemoryEvaluationStore();
        var lease = await s.LeaseAsync();
        var rule = Rate(0.5, TimeSpan.FromMinutes(10));
        await DeadLetterAsync(s.Store, "edge");
        var failedAt = s.Clock.Now;
        s.Clock.Now = failedAt + TimeSpan.FromMinutes(1);
        await SucceedAsync(s.Store, await CreateAsync(s.Store, Job("edge")));
        await DeadLetterAsync(s.Store, "edge");

        s.Clock.Now = failedAt + rule.Window!.Value + TimeSpan.FromTicks(ticksFromWindow);

        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(counted ? ["edge"] : [], "2 failures of 3 are above a half and 1 of 2 is not, so the window's first failure decides");
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task AFailureRate_CountsTheAttemptsEndedBeforeTheRulesFirstEvaluation_AsTheJobsHistoriesHoldThem()
    {
        var s = new MemoryEvaluationStore();
        var lease = await s.LeaseAsync();
        await EndAttemptsAsync(s.Store, "earlier", failed: 2, succeeded: 1);

        Subjects(await s.EvaluateAsync(lease, Rate(0.5, TimeSpan.FromMinutes(30)))).Should().Equal(
            ["earlier"], "this store counts exactly over the jobs' histories, whenever the rule was first evaluated");
    }
}
