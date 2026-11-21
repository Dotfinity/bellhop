namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's notification lease and its lease-checked writes, in the tables migration 5 adds, judged by the
/// database's clock. The checks are the in-memory store's, see <see cref="NotificationStoreChecks"/>; here the store's
/// time passes for real, so the leases that must expire are short.
/// </summary>
public sealed class NotificationLeaseStoreTests(PostgresServer server)
{
    // Long enough for the round trips a check makes before it lets the lease expire, under a loaded gate.
    private static readonly TimeSpan ShortLease = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond);

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public async Task AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewToken()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewTokenAsync(store, ShortLease, LetPassAsync);
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public async Task ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredToken()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredTokenAsync(store, ShortLease, LetPassAsync);
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-31")]
    public async Task AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseItAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothingAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLease()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLeaseAsync(store, ShortLease, LetPassAsync);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailed()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailedAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWritten()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-31")]
    public async Task PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySetting()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySettingAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task Deliveries_AreReadInIdOrder_PageByPage()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.Deliveries_AreReadInIdOrder_PageByPageAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-51")]
    public async Task ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOne()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOneAsync(store, nodes: 12, rounds: 15);
    }

    [Theory]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-12")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease(int seed)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        // Pauses of up to 0.3 s against a 0.4 s lease, so a node often finds the lease it held expired or taken.
        static Task Pause(Random random) => Task.Delay(random.Next(0, 300), TestContext.Current.CancellationToken);

        await NotificationStoreChecks.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLeaseAsync(
            store, nodes: 3, steps: 40, TimeSpan.FromMilliseconds(400), Pause, seed);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public async Task ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTime()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTimeAsync(
            store, Microsecond);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public async Task AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOne()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOneAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public async Task RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWritten()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public async Task DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCount()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCountAsync(
            store, span => PassTimeAsync(db, span));
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailed()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailedAsync(
            store, ShortLease, LetPassAsync);
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-31")]
    public async Task ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothingAsync(store);
    }

    // Each store has a pool of its own, as each node has, so the requests race on separate connections and stores.
    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-51")]
    public async Task ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDelivery()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var first = await db.CreateMigratedStoreAsync();
        await using var second = db.CreateStore();
        await using var third = db.CreateStore();
        await using var fourth = db.CreateStore();
        await NotificationStoreChecks.ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDeliveryAsync([first, second, third, fourth], requests: 24, rounds: 15);
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-31")]
    public async Task LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCount()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCountAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-31")]
    public async Task AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLease()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationStoreChecks.AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLeaseAsync(store, ShortLease, LetPassAsync);
    }

    // Every stored time of the schema moves back by the span and a second more, as the database's clock can step back a
    // little between statements: each due time and lease the database decides with now() has that much longer behind it.
    private static Task PassTimeAsync(TestDatabase db, TimeSpan span) =>
        db.ExecuteAsync(
            $$"""
            DO $$
            DECLARE t record;
            BEGIN
                FOR t IN
                    SELECT table_name, string_agg(format('%I = %I - interval %L', column_name, column_name, '{{(span + TimeSpan.FromSeconds(1)).Ticks / TimeSpan.TicksPerMicrosecond}} microseconds'), ', ') AS moves
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND data_type = 'timestamp with time zone'
                    GROUP BY table_name
                LOOP
                    EXECUTE format('UPDATE bellhop.%I SET %s', t.table_name, t.moves);
                END LOOP;
            END
            $$
            """);

    // The database's clock can step back by tens of milliseconds between statements, so the wait has room to spare.
    private static Task LetPassAsync(TimeSpan span) => Task.Delay(span + TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken);
}
