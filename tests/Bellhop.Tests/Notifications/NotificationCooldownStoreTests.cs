using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's decision of a rule's firing and its digests of ended rule cooldowns, judged by the store's own
/// clock, a fake that these tests move exactly. The checks are shared with the PostgreSQL store: see
/// <see cref="NotificationCooldownStoreChecks"/>.
/// </summary>
public sealed class NotificationCooldownStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    public Task EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCap() =>
        NotificationCooldownStoreChecks.EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCapAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-31")]
    public Task APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldown()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldownAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-31")]
    public Task AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothing()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothingAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicate()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicateAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public Task AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPending() =>
        NotificationCooldownStoreChecks.AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPendingAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothing()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothingAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public Task ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNone()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNoneAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothing()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task FiringsThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        NotificationCooldownStoreChecks.FiringsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(NewStore().Store);

    [Theory]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    [InlineData(10, 15)]
    [InlineData(3, 15)]
    [InlineData(10, 50)]
    public Task ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThem(int cap, int subjects)
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThemAsync(store, passTime, cap, subjects);
    }

    [Fact]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "TECH-31")]
    public Task TheCap_CountsPerRuleCooldown_NotPerSubjectCooldown()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.TheCap_CountsPerRuleCooldown_NotPerSubjectCooldownAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinally()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinallyAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCounted()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCountedAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-31")]
    public Task APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEnd()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEndAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "INV-410")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPending()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPendingAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public Task ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDelivery()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDeliveryAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicates()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicatesAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public Task ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAll()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAllAsync(store, passTime);
    }

    [Theory]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotReset(bool expire)
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotResetAsync(store, passTime, expire);
    }

    [Fact]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public Task TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicate() =>
        NotificationCooldownStoreChecks.TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicateAsync([NewStore().Store], rounds: 100);

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    public Task MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPending() =>
        NotificationCooldownStoreChecks.MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPendingAsync([NewStore().Store], rounds: 50);

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    public Task DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnce()
    {
        var (store, passTime) = NewStore();
        return NotificationCooldownStoreChecks.DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnceAsync([store], passTime, rounds: 20);
    }

    // The fake clock is exact, so the end of each cooldown is checked to the tick: open one tick before, closed at it.
    [Fact]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-12")]
    public async Task BothCooldowns_AreOpenATickBeforeTheirEnd_AndClosedExactlyAtIt()
    {
        var (store, passTime) = NewStore();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var a = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1);
        await NotificationCooldownStoreChecks.SendAsync(store, lease, a.Id);
        await passTime(NotificationCooldownStoreChecks.Cooldown - TimeSpan.FromTicks(1));

        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Duplicate);
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Capped);
        (await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Should().BeEmpty("one tick before its end the rule cooldown is open");

        await passTime(TimeSpan.FromTicks(1));

        NotificationCooldownStoreChecks.ExpectDigest((await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Should().ContainSingle().Subject, "dead-letters", 1, 1, "b");
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Pending, "at its end the subject cooldown is closed");
    }

    [Fact]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-12")]
    public async Task ARuleCooldownThatEnded_IsNotCountedByAFiringBeforeItsDigestPass_AndAFiringAtItsEndOpensANewOne()
    {
        var (store, passTime) = NewStore();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var a = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1);
        await NotificationCooldownStoreChecks.SendAsync(store, lease, a.Id);
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Capped);
        await passTime(NotificationCooldownStoreChecks.Cooldown);

        var c = await NotificationCooldownStoreChecks.FireAsync(store, lease, "c", cap: 1);
        Kind(c).Should().Be(NotificationCooldownStoreChecks.Pending, "at its end the rule cooldown is closed, though no digest pass ended it yet");
        Kind(await NotificationCooldownStoreChecks.FireAsync(store, lease, "d", cap: 1)).Should().Be(NotificationCooldownStoreChecks.Capped, "c opened a new rule cooldown at once");

        var digest = (await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Should().ContainSingle("only the ended rule cooldown is digested").Subject;
        NotificationCooldownStoreChecks.ExpectDigest(digest, "dead-letters", 1, 1, "b");
        (await store.GetNotificationDeliveriesAsync(0, 100, Ct)).Select(Kind).Should().Equal(
            nameof(NotificationDeliveryState.Sent),
            NotificationCooldownStoreChecks.Capped,
            NotificationCooldownStoreChecks.Pending,
            NotificationCooldownStoreChecks.Capped,
            NotificationCooldownStoreChecks.Pending);
    }

    private static string Kind(NotificationDelivery delivery) => NotificationCooldownStoreChecks.Kind(delivery);

    private static (InMemoryJobStore Store, Func<TimeSpan, Task> PassTime) NewStore()
    {
        var time = new FakeTimeProvider(JobNode.Start);
        return (new InMemoryJobStore(time), span =>
        {
            time.Advance(span);
            return Task.CompletedTask;
        });
    }
}
