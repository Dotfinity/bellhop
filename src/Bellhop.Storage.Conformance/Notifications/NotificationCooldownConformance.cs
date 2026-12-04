using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Notifications;

/// <summary>
/// The store's decision of a rule's firing and its digests of ended rule cooldowns: pending, duplicate, capped or
/// suppressed as the open cooldowns decide, judged by the store's time, and decided once when firings race.
/// </summary>
public abstract class NotificationCooldownConformance : StoreConformance
{
    private static Func<TimeSpan, Task> PassTime(ConformanceStore store) => time => store.PassTimeAsync(time, Ct);

    /// <summary>
    /// Each branch of the decision: Pending opens the subject and the rule cooldown, a firing for the same subject is a
    /// duplicate, one for another subject is Pending inside the open rule cooldown until the cap is reached and capped
    /// after; where both apply it is a duplicate, not capped. The deliveries are read back as returned.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public Task EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCap() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCapAsync(s.Store));

    /// <summary>
    /// A Pending firing inside an open rule cooldown opens its own subject cooldown but does not restart the rule
    /// cooldown: the rule cooldown ends at the length after the firing that opened it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-12")]
    public Task APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldown() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldownAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A firing every minute for one subject with the first delivery sent at once: the first is Pending, the next nine
    /// are duplicates, and the one 10 minutes after the first is Pending, so a suppressed delivery extends nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-12")]
    public Task AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothing() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothingAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A delivery created Pending that is marked Failed closes its subject cooldown but still counts towards its rule
    /// cooldown's cap, and leaves the rule cooldown open: with the cap reached, the next firing for its subject is capped,
    /// not a duplicate, and listed in the digest.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicate() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicateAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A delivery created Pending that is marked Failed closes its subject cooldown at once, before its length has
    /// passed: the next firing for the subject is Pending, and opens a new subject cooldown.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public Task AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPending() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPendingAsync(s.Store));

    /// <summary>
    /// Test deliveries and digests open, hold and count towards no cooldown: a test delivery requested while both
    /// cooldowns are open and the cap is reached is created Pending; one with the subject <c>test</c> opens no subject
    /// cooldown; pending ones hold no rule cooldown open past its length; and failed ones close nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothing() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothingAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A delivery created with CreateNotificationDeliveryAsync is created exactly as given, outside every cooldown: it is
    /// never suppressed by one, opens none, holds none open and takes none of the cap.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public Task ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNone() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNoneAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A firing or digest pass under a token that does not hold the lease, or whose lease expired, returns null and
    /// changes nothing: no delivery, no cooldown opened, no rule cooldown ended.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothing() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(s.Store, PassTime(s)));

    /// <summary>Firings that are not valid are refused, and nothing is written.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task FiringsThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.FiringsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(s.Store));

    /// <summary>
    /// One rule fires for many subjects within one rule cooldown: the first <paramref name="cap"/> are Pending, the rest
    /// capped; at most the cap are sent; and when the rule cooldown ends one digest names the capped ones, in order.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    [InlineData(10, 15)]
    [InlineData(3, 15)]
    [InlineData(10, 50)]
    public Task ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThem(int cap, int subjects) =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThemAsync(s.Store, PassTime(s), cap, subjects));

    /// <summary>
    /// The cap counts the rule cooldown, the rule's own period, not a subject cooldown: subjects whose cooldowns opened
    /// at different moments share one count, and the count starts again only when the rule cooldown ends.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "TECH-31")]
    public Task TheCap_CountsPerRuleCooldown_NotPerSubjectCooldown() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.TheCap_CountsPerRuleCooldown_NotPerSubjectCooldownAsync(s.Store, PassTime(s)));

    /// <summary>
    /// Two rules have cooldowns and caps of their own, and rules and subjects compare ordinally: a subject differing only
    /// in case is another subject, and a rule differing only in case another rule. Their digests come in the order their
    /// rule cooldowns opened.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinally() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinallyAsync(s.Store, PassTime(s)));

    /// <summary>
    /// The previous rule cooldown's digest, created and sent within the next rule cooldown, takes none of its cap.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCounted() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCountedAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A delivery created Pending that keeps being retried past the cooldown's length holds its subject cooldown and its
    /// rule cooldown open: its subject's firings are duplicates, other subjects are capped and no digest is created. Once
    /// it is sent, both end.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-12")]
    public Task APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEnd() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEndAsync(s.Store, PassTime(s)));

    /// <summary>
    /// A delivery created Pending that fails after the cooldown's length closes its subject cooldown at once; the rule
    /// cooldown ends once no other delivery created in it is pending.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPending() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPendingAsync(s.Store, PassTime(s)));

    /// <summary>
    /// The digest is created only once the rule cooldown has ended, and only once: a pending delivery delays it, a second
    /// pass creates none, a subject capped twice is two deliveries of one subject, and the digest is a Pending delivery
    /// due at once that is updated like any other.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public Task ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDelivery() =>
        StoreCheckAsync(async s =>
        {
            // The check reads the digest as due right after creating it, both by the store's time.
            await s.FreezeTimeAsync(Ct);
            await NotificationCooldownStoreChecks.ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDeliveryAsync(
                s.Store, s.ClockStepBack, PassTime(s));
        });

    /// <summary>A rule cooldown with nothing capped ends without a digest even with duplicates.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicates() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicatesAsync(s.Store, PassTime(s)));

    /// <summary>
    /// More than <see cref="Bellhop.Notifications.NotificationDigest.MaxSubjects"/> distinct subjects capped: the digest
    /// lists the first of them, in the order each was first capped, and counts them all.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAll() =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAllAsync(s.Store, PassTime(s)));

    /// <summary>
    /// The lease moves from a1 to a2, by release or by expiry, inside open cooldowns: a2's firings see them, the cap's
    /// count is not reset, a1's stale token writes nothing, and a2 creates the digest when the rule cooldown ends.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotReset(bool expire) =>
        StoreCheckAsync(s => NotificationCooldownStoreChecks.ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotResetAsync(s.Store, PassTime(s), expire));

    /// <summary>
    /// Two firings at once for one rule and subject, round after round, spread over the given stores: exactly one is
    /// Pending and the other a duplicate.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public Task TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicate() =>
        StoreCheckAsync(async s => await NotificationCooldownStoreChecks.TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicateAsync(await NodesAsync(s, 2), RaceRoundCount));

    /// <summary>
    /// More firings at once than the cap leaves room for, each for a subject of its own, round after round on a rule of
    /// the round's own: exactly the cap are Pending, the rest capped.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public Task MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPending() =>
        StoreCheckAsync(async s => await NotificationCooldownStoreChecks.MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPendingAsync(await NodesAsync(s, 4), RaceRoundCount));

    /// <summary>
    /// Digest passes at once with firings, on rules whose cooldowns ended with deliveries capped: each rule cooldown gets
    /// exactly one digest across every pass, and each new rule cooldown takes exactly the cap.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public Task DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnce() =>
        StoreCheckAsync(async s => await NotificationCooldownStoreChecks.DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnceAsync(await NodesAsync(s, 3), PassTime(s), RaceRoundCount));
}
