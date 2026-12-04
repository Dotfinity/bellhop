using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Notifications;

/// <summary>
/// Alert rules evaluated by the store: each event alerted once per rule version, rule versions started and resumed, and
/// the conditions (failure rate, queue depth, throttle starvation) judged by the store's time.
/// </summary>
public abstract class NotificationEvaluationConformance : StoreConformance
{
    /// <summary>
    /// A version's first evaluation records it and creates nothing, so a dead-letter before it is never alerted by it;
    /// one after it is alerted by the next evaluation, once, and evaluating again creates nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public Task TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_Once() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_OnceAsync);

    /// <summary>Every event trigger starts at its first evaluation, and no condition trigger ever starts.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStarts() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStartsAsync);

    /// <summary>
    /// An edit of a rule's threshold, tolerance or trigger starts a new version, so what the store recorded before its
    /// first evaluation is not alerted by it; an edit of its channel, template or cooldown keeps the version, which goes on
    /// alerting from where it was.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNot() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNotAsync);

    /// <summary>A rule removed and added back continues where it stopped, and alerts what happened while it was away.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAway() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAwayAsync);

    /// <summary>
    /// A tolerance edit that is rolled back: both versions watch the misses. The edited version delivered one miss for the
    /// name; the rolled-back version then alerts the miss that happened after the edited one's last evaluation, but not the
    /// one the edited version delivered; and the edited version, back again, alerts neither.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDelivered() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDeliveredAsync);

    /// <summary>
    /// A rename is a new rule for both marks: the new name starts anew, and when the rename is rolled back the old name
    /// alerts what happened while it was away, including what the new name delivered.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDelivered() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDeliveredAsync);

    /// <summary>
    /// An event recorded between an old version's last evaluation and the new version's first, for an edit or a rename
    /// that is not rolled back, is alerted by neither.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeither() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeitherAsync);

    /// <summary>
    /// An evaluation under a token that does not hold the lease returns null and changes nothing: it records no version,
    /// moves no version on, marks no event and creates no delivery, so the holder's evaluations find everything.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothing() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync);

    /// <summary>
    /// A delivery the cooldowns create Suppressed, by the cap or as a duplicate, still marks its event delivered, so the
    /// event is not delivered again once the cooldowns have ended.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgain() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgainAsync);

    /// <summary>Two rules watching the same events each alert each event once.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public Task TwoRulesWatchingTheSameEvents_EachAlertEachEventOnce() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.TwoRulesWatchingTheSameEvents_EachAlertEachEventOnceAsync);

    /// <summary>
    /// A job dead-lettered, requeued (one, or several as a bulk requeue does) and dead-lettered again gets a delivery for
    /// each dead-letter: each recorded state change is its own event.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-31")]
    public Task AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetter() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetterAsync);

    /// <summary>
    /// A job deleted, or removed by retention, before an evaluation found its dead-letter is not alerted; a dead-letter of a
    /// job still stored is.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlerted() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlertedAsync);

    /// <summary>
    /// MaxFirings pages the events, oldest first: a full page says More and the next evaluation goes on from it. For a rule
    /// that also watches a condition (RecurringLate), the condition is read by every evaluation but the one that starts
    /// the version, a full page of events or not, and a full page of its subjects says More too.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFull() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFullAsync);

    /// <summary>
    /// A rule that watches the third failed attempt, of a job with five, alerts that attempt only, with the job's id as
    /// subject; with three, the final attempt that dead-letters the job counts; a timeout counts; with a threshold of six,
    /// a job of five attempts never fires it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-31")]
    public Task RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOther() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOtherAsync);

    /// <summary>
    /// The third attempt interrupted by a lease expiry, or released at shutdown, is not a failed attempt. A release takes
    /// the attempt back, so the next claim is the third again and its failure fires the rule; after an interruption the
    /// next is the fourth, which does not.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-31")]
    public Task AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThird() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThirdAsync);

    /// <summary>A requeue starts the attempt count again, so the next third failure is alerted again.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgain() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgainAsync);

    /// <summary>
    /// Each record of missed instants is one delivery, with the recurring job's name as subject, whether a trigger, a
    /// schedule change or a pause wrote it, and however many instants it covers; a miss is alerted though the next
    /// occurrence ran and finished after it. Instants that fall due while the job is paused are no miss and alert nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinished() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinishedAsync);

    /// <summary>
    /// An occurrence whose job was created more than the tolerance after its due time is alerted once; one created
    /// within the tolerance is not.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public Task AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNot() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNotAsync);

    /// <summary>
    /// An active recurring job whose stored next run is more than the tolerance in the past, as when no worker runs its
    /// trigger, fires the rule as a condition; one within the tolerance, and a paused one, do not; and while the subject
    /// cooldown is open the condition records nothing more.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNot() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNotAsync);

    /// <summary>
    /// A node silent for NodeLostAfter is alerted once, with its id as subject, and one silent for less is not; a node that
    /// keeps sending heartbeats never is; with NodeLostAfter at 2 minutes, a node 2 minutes silent is.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    [InlineData(5)]
    [InlineData(2)]
    public Task ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNot(int nodeLostAfterMinutes) =>
        EvaluationCheckAsync(s => NotificationEvaluationStoreChecks.ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNotAsync(s, TimeSpan.FromMinutes(nodeLostAfterMinutes)));

    /// <summary>
    /// A node that recorded a clean stop is not alerted, until a heartbeat clears the stop; a node lost, beating again and
    /// lost again is alerted twice; a node lost before the version's start is not alerted by it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "TECH-31")]
    public Task ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNever() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNeverAsync);

    /// <summary>
    /// An evaluation that is not valid is refused before anything is read or written: no version is recorded, so a later
    /// valid evaluation still starts it. A clean stop of a node that is not a valid id is refused.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    public Task EvaluationsThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.EvaluationsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync);

    /// <summary>
    /// A job name whose failed attempts are more than the threshold of its ended attempts in the window fires the rule,
    /// with the name as subject, each name its own; at the threshold, or below, it does not. An attempt interrupted by a
    /// lease expiry or released at shutdown is neither a failure nor an ended attempt.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public Task AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailures() =>
        EvaluationCheckAsync(NotificationConditionStoreChecks.AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailuresAsync);

    /// <summary>Failures outside the window do not count.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public Task FailuresOutsideTheWindow_DoNotCount() =>
        EvaluationCheckAsync(NotificationConditionStoreChecks.FailuresOutsideTheWindow_DoNotCountAsync);

    /// <summary>
    /// A queue with more Enqueued jobs than the threshold fires the rule, with the queue as subject, each queue its own; a
    /// paused queue counts as any other; a queue at the threshold, or whose other jobs are processing, does not.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-31")]
    public Task AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNot() =>
        EvaluationCheckAsync(NotificationConditionStoreChecks.AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNotAsync);

    /// <summary>
    /// A throttle key at its limit (a concurrency key with as many processing jobs as its Max, a rate-limit key whose
    /// window's starts are used up) whose held-back job has waited Enqueued longer than the tolerance fires the rule, each
    /// key its own; a key whose job waited less, whose job waits in a paused queue, or that is not at its limit (nothing
    /// is processing it) does not; nor does any key while the maintenance pause is on.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "TECH-31")]
    public Task AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHolds() =>
        EvaluationCheckAsync(NotificationConditionStoreChecks.AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHoldsAsync);

    /// <summary>
    /// A lasting condition records nothing while its subject cooldown is open, or once the cap suppressed it in the open
    /// rule cooldown, so the digest lists it once; it fires again once the cooldowns end, and at once after its delivery
    /// failed.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailure() =>
        EvaluationCheckAsync(NotificationConditionStoreChecks.ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailureAsync);

    /// <summary>
    /// MaxFirings bounds the subjects one evaluation fires, in ordinal order; the subjects it skips for an open cooldown are
    /// not counted, so the next evaluation fires the rest.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-31")]
    public Task MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCount() =>
        EvaluationCheckAsync(NotificationConditionStoreChecks.MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCountAsync);

    /// <summary>
    /// A lease holder bound to namespace a evaluates every namespace: dead-letters, failed attempts, misses, late starts,
    /// jobs not started, lost nodes, deep queues, starved keys and failure rates of namespace b fire a's rules, and a queue's
    /// depth is summed over both. a's own reads still see nothing of b's.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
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
        EvaluationCheckAsync(NotificationConditionStoreChecks.AHolderBoundToOneNamespace_AlertsWhatHappensInAnother_WhileItsOwnReadsStillDoNotSeeItAsync, StoreCapabilities.Namespaces);

    /// <summary>
    /// An occurrence whose job was created late, but which is no longer stored when the rule reads the start, fires
    /// nothing: its lateness is judged from the occurrence.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    public Task ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothing() =>
        EvaluationCheckAsync(NotificationEvaluationStoreChecks.ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothingAsync);
}
