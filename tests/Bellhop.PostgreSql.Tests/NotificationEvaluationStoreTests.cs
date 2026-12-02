namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's evaluation of notification rules, in the tables, columns and indexes migration 15 adds. The
/// checks are the in-memory store's, see <see cref="NotificationEvaluationStoreChecks"/> and
/// <see cref="NotificationConditionStoreChecks"/>; here the store's time passes by moving every stored time of the schema
/// back, and before each evaluation the checks wait until the server's transaction horizon has passed every write so far.
/// Also what only this store shows: a failure rate counts from the store's first evaluation of one.
/// </summary>
public sealed class NotificationEvaluationStoreTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public async Task TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_Once()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_OnceAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public async Task EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStarts()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStartsAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public async Task AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNot()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNotAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAway()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAwayAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public async Task ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDelivered()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDeliveredAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDelivered()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDeliveredAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public async Task AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeither()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeitherAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public async Task AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothing()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public async Task AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgain()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgainAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public async Task TwoRulesWatchingTheSameEvents_EachAlertEachEventOnce()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.TwoRulesWatchingTheSameEvents_EachAlertEachEventOnceAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public async Task AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetter()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetterAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlerted()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlertedAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public async Task MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFull()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFullAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-31")]
    public async Task RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOther()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOtherAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-31")]
    public async Task AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThird()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThirdAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgain()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgainAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinished()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinishedAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNot()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNotAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public async Task ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNot()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNotAsync(store);
    }

    [Theory]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    [InlineData(5)]
    [InlineData(2)]
    public async Task ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNot(int nodeLostAfterMinutes)
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNotAsync(store, TimeSpan.FromMinutes(nodeLostAfterMinutes));
    }

    [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public async Task ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNever()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNeverAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    public async Task EvaluationsThatAreNotValid_AreRefused_AndNothingIsWritten()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.EvaluationsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailures()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailuresAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task FailuresOutsideTheWindow_DoNotCount()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.FailuresOutsideTheWindow_DoNotCountAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-31")]
    public async Task AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNot()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNotAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "TECH-31")]
    public async Task AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHolds()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHoldsAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailure()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailureAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-31")]
    public async Task MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCount()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCountAsync(store);
    }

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
    public async Task AHolderBoundToOneNamespace_AlertsWhatHappensInAnother_WhileItsOwnReadsStillDoNotSeeIt()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationConditionStoreChecks.AHolderBoundToOneNamespace_AlertsWhatHappensInAnother_WhileItsOwnReadsStillDoNotSeeItAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public async Task ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothing()
    {
        await using var store = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationStoreChecks.ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothingAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task AFailureRate_CountsOnlyTheAttemptsThatEndedAfterTheStoresFirstEvaluationOfOne()
    {
        await using var s = await PostgresEvaluationStore.CreateAsync(server);
        var lease = await s.LeaseAsync();
        await NotificationConditionStoreChecks.EndAttemptsAsync(s.Store, "earlier", failed: 2, succeeded: 1);

        var rule = NotificationConditionStoreChecks.Rate(0.5, TimeSpan.FromMinutes(30));
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("the counting starts at the first evaluation of a failure rate");
        await NotificationConditionStoreChecks.EndAttemptsAsync(s.Store, "later", failed: 2, succeeded: 1);

        EvaluationStore.Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(["later"]);
    }
}
