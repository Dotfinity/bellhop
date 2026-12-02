using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.NamespaceStoreChecks;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store keeps jobs and what belongs to them per namespace in one schema, and shares the rest by name:
/// the checks are shared with the in-memory store's tests, see <see cref="Bellhop.Tests.TestSupport.NamespaceStoreChecks"/>,
/// each run with two namespaces other than the default and with the default one on either side, both stores bound
/// to one database through <see cref="PostgreSqlJobStore.ForNamespace"/>. The cases after them are about ForNamespace
/// itself.
/// </summary>
public sealed class NamespaceStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Pairs => new()
    {
        { "orders", "billing" },
        { StoreNamespace.Default, "billing" },
        { "orders", StoreNamespace.Default },
    };

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAll(string a, string b) =>
        RunAsync(a, b, AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAllAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreated(string a, string b) =>
        RunAsync(a, b, ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreatedAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBs(string a, string b) =>
        RunAsync(a, b, ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWere(string a, string b) =>
        RunAsync(a, b, WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWereAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuations(string a, string b) =>
        RunAsync(a, b, AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuationsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatch(string a, string b) =>
        RunAsync(a, b, ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatchAsync);

    [Theory]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-125")]
    [MemberData(nameof(Pairs))]
    public Task AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolder(string a, string b) =>
        RunAsync(a, b, AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolderAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInB(string a, string b) =>
        RunAsync(a, b, TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInBAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobs(string a, string b) =>
        RunAsync(a, b, PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOther(string a, string b) =>
        RunAsync(a, b, NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOtherAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBs(string a, string b) =>
        RunAsync(a, b, RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespace(string a, string b) =>
        RunAsync(a, b, JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespaceAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobs(string a, string b) =>
        RunAsync(a, b, QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task TheMaintenancePause_IsShared_SoASetsItForB(string a, string b) =>
        RunAsync(a, b, TheMaintenancePause_IsShared_SoASetsItForBAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStarts(string a, string b) =>
        RunAsync(a, b, Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStartsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOther(string a, string b) =>
        RunAtFrozenNowAsync(a, b, TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOtherAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespace(string a, string b) =>
        RunAsync(a, b, RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespaceAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesIt(string a, string b) =>
        RunAsync(a, b, (x, y, ct) => RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesItAsync(x, y, b, ct));

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNone(string a, string b) =>
        RunAsync(a, b, ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNoneAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Pairs))]
    public Task TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndex(string a, string b) =>
        RunAsync(a, b, TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndexAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [MemberData(nameof(Pairs))]
    public Task CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJob(string a, string b) =>
        RunAsync(a, b, CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJobAsync);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-125")]
    public async Task ForNamespace_GivesOneStorePerName_ThisStoreForItsOwn_AndTheSameFamilyFromAnyOfThem()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = db.CreateStore();
        await using var other = db.CreateStore();

        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");

        orders.Should().NotBeSameAs(root);
        billing.Should().NotBeSameAs(orders);
        root.ForNamespace("orders").Should().BeSameAs(orders, "a namespace has one store over the same connections");
        root.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "a store is its own namespace's");
        orders.ForNamespace("orders").Should().BeSameAs(orders);
        orders.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "a view gives the store it was created from for that one's namespace");
        orders.ForNamespace("billing").Should().BeSameAs(billing);
        root.ForNamespace("audit").Should().BeSameAs(billing.ForNamespace("audit"), "a namespace first bound from any view is the family's");
        other.ForNamespace("orders").Should().NotBeSameAs(orders, "another store has views of its own");
        await using var ofOrders = db.CreateStore(namespaceName: "orders");
        ofOrders.ForNamespace("orders").Should().BeSameAs(ofOrders, "a store created for a namespace is that namespace's");
        ofOrders.ForNamespace(StoreNamespace.Default).Should().NotBeSameAs(ofOrders);
    }

    [Theory]
    [Trait("Req", "TECH-37")]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("1orders")]
    [InlineData("orders-eu")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    public async Task ForNamespace_AndTheConstructor_RefuseAnInvalidName(string name)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = db.CreateStore();

        FluentActions.Invoking(() => root.ForNamespace(name)).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("namespaceName");
        FluentActions.Invoking(() => db.CreateStore(namespaceName: name)).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("namespaceName");
        FluentActions.Invoking(() => root.ForNamespace(null!)).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("namespaceName");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-125")]
    public async Task Views_ShareTheCreatingStoresConnections_DisposingOneDoesNothing_AndDisposingTheCreatingStoreEndsThemAll()
    {
        await using var db = await server.CreateDatabaseAsync();
        var root = await db.CreateMigratedStoreAsync();
        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");
        JobId ofOrders;
        try
        {
            await root.GetUtcNowAsync(Ct);
            var sessions = await SessionsAsync(db);
            ofOrders = (await orders.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
            await billing.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
            (await orders.GetJobAsync(ofOrders, Ct)).Should().NotBeNull();
            (await billing.GetQueueDepthsAsync(Ct)).Should().Equal(new Dictionary<string, long> { ["default"] = 1 });

            (await SessionsAsync(db)).Should().Be(sessions, "the views run on the creating store's pool, which already held a connection");

            await orders.DisposeAsync();
            orders.Dispose();
            await billing.DisposeAsync();

            (await orders.GetJobAsync(ofOrders, Ct)).Should().NotBeNull("disposing a view leaves it and the connections it shares working");
            (await billing.GetQueueDepthsAsync(Ct)).Should().ContainKey("default");
            (await root.GetUtcNowAsync(Ct)).Should().BeAfter(DateTimeOffset.MinValue);
            root.ForNamespace("orders").Should().BeSameAs(orders, "a disposed view is still the namespace's");
        }
        finally
        {
            await root.DisposeAsync();
        }

        await FluentActions.Awaiting(() => orders.GetJobAsync(ofOrders, Ct)).Should().ThrowAsync<ObjectDisposedException>("the creating store closed the connections its views share");
        await FluentActions.Awaiting(() => billing.GetUtcNowAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
        await Polling.UntilAsync(async () => await SessionsAsync(db) == 0, "the creating store's connections are closed");
    }

    // For a check that reads a delivery as due right after creating it, both by now(): the Docker VM's clock can step
    // back between the two statements.
    private async Task RunAtFrozenNowAsync(string a, string b, Func<IJobStore, IJobStore, CancellationToken, Task> check)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var migrated = await db.CreateMigratedStoreAsync();
        var now = await FrozenNow.InstallAsync(db);
        await using var root = now.CreateStore();
        await check(root.ForNamespace(a), root.ForNamespace(b), Ct);
    }

    private async Task RunAsync(string a, string b, Func<IJobStore, IJobStore, CancellationToken, Task> check)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        await check(root.ForNamespace(a), root.ForNamespace(b), Ct);
    }

    private async Task RunAsync(string a, string b, Func<IJobStore, IJobStore, Func<TimeSpan, Task>, CancellationToken, Task> check)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        await check(root.ForNamespace(a), root.ForNamespace(b), time => PassTimeAsync(db, time), Ct);
    }

    // Every stored time of the schema moves back, so each wait, lease and retention the database decides with now() has
    // that much longer behind it, in every namespace.
    private static Task PassTimeAsync(TestDatabase db, TimeSpan time) =>
        db.ExecuteAsync(
            $$"""
            DO $$
            DECLARE t record;
            BEGIN
                FOR t IN
                    SELECT table_name, string_agg(format('%I = %I - interval %L', column_name, column_name, '{{((long)Math.Ceiling(time.TotalSeconds)).ToString(CultureInfo.InvariantCulture)}} seconds'), ', ') AS moves
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND data_type = 'timestamp with time zone'
                    GROUP BY table_name
                LOOP
                    EXECUTE format('UPDATE bellhop.%I SET %s', t.table_name, t.moves);
                END LOOP;
            END
            $$
            """);

    /// <summary>The sessions connected to the test's database, besides the one asking.</summary>
    private static Task<long> SessionsAsync(TestDatabase db) =>
        db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");
}
