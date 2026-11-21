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
