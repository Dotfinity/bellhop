using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance;

/// <summary>
/// The notification lease and its lease-checked writes, judged by the store's time: one holder at a time, renewals and
/// releases only by it, deliveries written and read as the contract says, and races for the lease won once.
/// </summary>
public abstract class NotificationConformance : StoreConformance
{
    /// <summary>The lease a holder takes, which the checks let expire by passing the store's time.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    /// <summary>The seeds of the runs of nodes writing at random moments.</summary>
    public static TheoryData<int> Seeds => new(Enumerable.Range(1, 20));

    // A lease expires once its whole length is behind it, so a tick more passes.
    private static Func<TimeSpan, Task> LetPass(ConformanceStore store) => span => store.PassTimeAsync(span + TimeSpan.FromTicks(1), Ct);

    /// <summary>A free lease is taken by one node, until it expires, then another takes it with a new token.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public Task AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewToken() =>
        StoreCheckAsync(s => NotificationStoreChecks.AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewTokenAsync(s.Store, Lease, LetPass(s)));

    /// <summary>A renewal extends the holder's lease, and is refused for any other or expired token.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public Task ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredToken() =>
        StoreCheckAsync(s => NotificationStoreChecks.ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredTokenAsync(s.Store, Lease, LetPass(s)));

    /// <summary>A released lease is free at once, and only its holder can release it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public Task AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseIt() =>
        StoreCheckAsync(s => NotificationStoreChecks.AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseItAsync(s.Store));

    /// <summary>A write under the holder's token lands, and any other token's write changes nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothing() =>
        StoreCheckAsync(s => NotificationStoreChecks.AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothingAsync(s.Store));

    /// <summary>
    /// A holder whose lease expired during a pause and was taken by another node lands a write it prepared before the
    /// pause: it fails, and so does every later one under its old token.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLease() =>
        StoreCheckAsync(s => NotificationStoreChecks.AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLeaseAsync(s.Store, Lease, LetPass(s)));

    /// <summary>An update writes a pending delivery only, until it is sent or failed.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailed() =>
        StoreCheckAsync(s => NotificationStoreChecks.AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailedAsync(s.Store));

    /// <summary>Deliveries and updates that are not valid are refused, and nothing is written.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        StoreCheckAsync(s => NotificationStoreChecks.DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(s.Store));

    /// <summary>Published rules replace the ones before, and are read back with every setting.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-31")]
    public Task PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySetting() =>
        StoreCheckAsync(s => NotificationStoreChecks.PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySettingAsync(s.Store));

    /// <summary>Deliveries are read in id order, page by page.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task Deliveries_AreReadInIdOrder_PageByPage() =>
        StoreCheckAsync(s => NotificationStoreChecks.Deliveries_AreReadInIdOrder_PageByPageAsync(s.Store));

    /// <summary>Many nodes racing for a free lease are each time won by exactly one.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-51")]
    public Task ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOne() =>
        StoreCheckAsync(s => NotificationStoreChecks.ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOneAsync(s.Store, nodes: 16, RaceRounds));

    /// <summary>Nodes writing at random moments land only the writes of the take that holds the lease.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    [MemberData(nameof(Seeds), MemberType = typeof(NotificationConformance))]
    public Task NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease(int seed) =>
        StoreCheckAsync(async s =>
        {
            // Each pause lets up to half the lease pass, so a node often finds the lease it held expired. The nodes pause at
            // once, so one passing of time at a time.
            using var passing = new SemaphoreSlim(1);
            async Task PauseAsync(Random random)
            {
                await passing.WaitAsync(Ct);
                try
                {
                    await s.PassTimeAsync(TimeSpan.FromSeconds(random.Next(0, 30)), Ct);
                }
                finally
                {
                    passing.Release();
                }

                await Task.Yield();
            }

            await NotificationStoreChecks.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLeaseAsync(
                s.Store, nodes: 3, steps: 300, Lease, PauseAsync, seed);
        });

    /// <summary>
    /// A delivery is due when it is created; each update that keeps it pending makes it due its retry delay after the
    /// store's time of that write, and the update that makes it sent or failed keeps the due time it had.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public Task ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTime() =>
        StoreCheckAsync(s => NotificationStoreChecks.ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTimeAsync(s.Store, s.TimeResolution));

    /// <summary>An updates error is written kept when a later update gives none, and replaced when it gives one.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public Task AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOne() =>
        StoreCheckAsync(s => NotificationStoreChecks.AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOneAsync(s.Store));

    /// <summary>Retry delays errors and reads that are not valid are refused, and nothing is written.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public Task RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWritten() =>
        StoreCheckAsync(s => NotificationStoreChecks.RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(s.Store));

    /// <summary>
    /// Only pending deliveries are due, each once the store's time reaches its due time; they are read earliest due first,
    /// then by id, at most as many as asked for.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public Task DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCount() =>
        StoreCheckAsync(s => NotificationStoreChecks.DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCountAsync(s.Store, time => s.PassTimeAsync(time, Ct)));

    /// <summary>
    /// A test request needs no lease: it creates a pending test delivery for a published rule, or returns the one still
    /// pending, and creates a new one once that one is sent or failed. The lease holder writes it as any delivery.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public Task ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailed() =>
        StoreCheckAsync(s => NotificationStoreChecks.ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailedAsync(s.Store, Lease, LetPass(s)));

    /// <summary>A test request for a name no published rule has exactly returns null, and writes nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-31")]
    public Task ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothing() =>
        StoreCheckAsync(s => NotificationStoreChecks.ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothingAsync(s.Store));

    /// <summary>
    /// Many requests at once, for two rules, from requesting nodes spread over the given stores, round after round: each
    /// round creates exactly one test delivery per rule, which every request of that rule returns.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-51")]
    public Task ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDelivery() =>
        StoreCheckAsync(async s => await NotificationStoreChecks.ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDeliveryAsync(await NodesAsync(s, 4), requests: 32, RaceRounds));

    /// <summary>Latest deliveries are read newest first of every state or of one up to the count.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public Task LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCount() =>
        StoreCheckAsync(s => NotificationStoreChecks.LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCountAsync(s.Store));

    /// <summary>
    /// A holder whose lease expired and was taken by another node claims an attempt and writes its outcome, as a sender that
    /// paused mid-delivery would: both fail, and the delivery keeps its attempts, due time and error.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public Task AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLease() =>
        StoreCheckAsync(s => NotificationStoreChecks.AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLeaseAsync(s.Store, Lease, LetPass(s)));
}
