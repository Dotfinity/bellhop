using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's notification lease and its lease-checked writes, judged by the store's own clock, which these
/// tests move. The checks are shared with the PostgreSQL store: see <see cref="NotificationStoreChecks"/>.
/// </summary>
public sealed class NotificationLeaseStoreTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public Task AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewToken()
    {
        var (store, letPass) = NewStore();
        return NotificationStoreChecks.AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewTokenAsync(store, Lease, letPass);
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public Task ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredToken()
    {
        var (store, letPass) = NewStore();
        return NotificationStoreChecks.ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredTokenAsync(store, Lease, letPass);
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public Task AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseIt() =>
        NotificationStoreChecks.AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseItAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothing() =>
        NotificationStoreChecks.AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothingAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLease()
    {
        var (store, letPass) = NewStore();
        return NotificationStoreChecks.AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLeaseAsync(store, Lease, letPass);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailed() =>
        NotificationStoreChecks.AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailedAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        NotificationStoreChecks.DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-31")]
    public Task PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySetting() =>
        NotificationStoreChecks.PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySettingAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task Deliveries_AreReadInIdOrder_PageByPage() =>
        NotificationStoreChecks.Deliveries_AreReadInIdOrder_PageByPageAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-12")]
    public Task ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOne() =>
        NotificationStoreChecks.ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOneAsync(NewStore().Store, nodes: 16, rounds: 50);

    [Theory]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(Seeds))]
    public Task NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease(int seed)
    {
        var clock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);

        // Each pause moves the store's time on by up to half the lease, so a node often finds the lease it held expired. The
        // nodes move it at once, so each move is made under a lock: a lost update would move the store's clock back.
        var moving = new Lock();
        async Task Pause(Random random)
        {
            lock (moving)
            {
                clock.Now += TimeSpan.FromSeconds(random.Next(0, 30));
            }

            await Task.Yield();
        }

        return NotificationStoreChecks.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLeaseAsync(
            store, nodes: 3, steps: 300, Lease, Pause, seed);
    }

    public static TheoryData<int> Seeds => new(Enumerable.Range(1, 20));

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public Task ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTime() =>
        NotificationStoreChecks.ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTimeAsync(
            NewStore().Store, TimeSpan.FromTicks(1));

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public Task AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOne() =>
        NotificationStoreChecks.AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOneAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public Task RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        NotificationStoreChecks.RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public Task DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCount()
    {
        var (store, passTime) = NewStoreWithExactTime();
        return NotificationStoreChecks.DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCountAsync(store, passTime);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-12")]
    public async Task APendingDelivery_IsDueExactlyAtItsDueTimeByTheStoresClock_AndNotATickBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, passTime) = NewStoreWithExactTime();
        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromDays(1), ct))!;
        var delivery = (await store.CreateNotificationDeliveryAsync(lease.Token, NotificationStoreChecks.Delivery(), ct))!;
        var retryAfter = TimeSpan.FromTicks(100_000_007);
        var written = (await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = delivery.Id, State = NotificationDeliveryState.Pending, Attempts = 1, RetryAfter = retryAfter }, ct))!;

        await passTime(retryAfter - TimeSpan.FromTicks(1));
        (await store.GetDueNotificationDeliveriesAsync(10, ct)).Should().BeEmpty("one tick before its due time it is not due");

        await passTime(TimeSpan.FromTicks(1));
        (await store.GetDueNotificationDeliveriesAsync(10, ct)).Should().Equal([written], "at its due time it is due");
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailed()
    {
        var (store, letPass) = NewStore();
        return NotificationStoreChecks.ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailedAsync(
            store, Lease, letPass);
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-31")]
    public Task ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothing() =>
        NotificationStoreChecks.ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothingAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-12")]
    public Task ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDelivery() =>
        NotificationStoreChecks.ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDeliveryAsync([NewStore().Store], requests: 32, rounds: 50);

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public Task LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCount() =>
        NotificationStoreChecks.LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCountAsync(NewStore().Store);

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public Task AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLease()
    {
        var (store, letPass) = NewStore();
        return NotificationStoreChecks.AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLeaseAsync(store, Lease, letPass);
    }

    private static (InMemoryJobStore Store, Func<TimeSpan, Task> PassTime) NewStoreWithExactTime()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), span =>
        {
            clock.Now += span;
            return Task.CompletedTask;
        });
    }

    private static (InMemoryJobStore Store, Func<TimeSpan, Task> LetPass) NewStore()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), span =>
        {
            clock.Now += span + TimeSpan.FromTicks(1);
            return Task.CompletedTask;
        });
    }
}
