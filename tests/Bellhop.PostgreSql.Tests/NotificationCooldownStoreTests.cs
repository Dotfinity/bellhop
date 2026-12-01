using System.Globalization;
using Bellhop.Notifications;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's decision of a rule's firing and its digests of ended rule cooldowns, in the columns and table
/// migration 14 adds, judged by the database's clock. The checks are the in-memory store's, see
/// <see cref="NotificationCooldownStoreChecks"/>; here the store's time passes by moving every stored time of the schema
/// back. Also what only this store can show: a firing and a digest pass wait for a write under the lease that is in
/// flight, and decide on what it committed.
/// </summary>
public sealed class NotificationCooldownStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public async Task EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCap()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCapAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public async Task APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldown()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldownAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "TECH-31")]
    public async Task AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothingAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicate()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicateAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public async Task AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPending()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPendingAsync(store);
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothingAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public async Task ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNone()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNoneAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public async Task FiringsThatAreNotValid_AreRefused_AndNothingIsWritten()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.FiringsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(store);
    }

    [Theory]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    [InlineData(10, 15)]
    [InlineData(3, 15)]
    [InlineData(10, 50)]
    public async Task ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThem(int cap, int subjects)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThemAsync(store, PassTime(db), cap, subjects);
    }

    [Fact]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "TECH-31")]
    public async Task TheCap_CountsPerRuleCooldown_NotPerSubjectCooldown()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.TheCap_CountsPerRuleCooldown_NotPerSubjectCooldownAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinally()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinallyAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCounted()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCountedAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEnd()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEndAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "INV-410")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPending()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPendingAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "TECH-31")]
    public async Task ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDelivery()
    {
        // The check reads the digest as due right after creating it, both by now(): the Docker VM's clock can step back
        // between the two statements, so the store's sessions see a now() the test froze.
        await using var db = await server.CreateDatabaseAsync();
        await using var migrated = await db.CreateMigratedStoreAsync();
        var now = await FrozenNow.InstallAsync(db);
        await using var store = now.CreateStore();
        await NotificationCooldownStoreChecks.ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDeliveryAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    public async Task ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicates()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicatesAsync(store, PassTime(db));
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAll()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAllAsync(store, PassTime(db));
    }

    [Theory]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotReset(bool expire)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await NotificationCooldownStoreChecks.ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotResetAsync(store, PassTime(db), expire);
    }

    // Each store has a pool of its own, as each node has, so the firings race on separate connections and stores.
    [Fact]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public async Task TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicate()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var first = await db.CreateMigratedStoreAsync();
        await using var second = db.CreateStore();
        await NotificationCooldownStoreChecks.TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicateAsync([first, second], rounds: 30);
    }

    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public async Task MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPending()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var first = await db.CreateMigratedStoreAsync();
        await using var second = db.CreateStore();
        await using var third = db.CreateStore();
        await using var fourth = db.CreateStore();
        await NotificationCooldownStoreChecks.MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPendingAsync([first, second, third, fourth], rounds: 15);
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-51")]
    public async Task DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var first = await db.CreateMigratedStoreAsync();
        await using var second = db.CreateStore();
        await using var third = db.CreateStore();
        await NotificationCooldownStoreChecks.DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnceAsync([first, second, third], PassTime(db), rounds: 5);
    }

    // A send outcome in flight holds the lease row FOR SHARE, as UpdateNotificationDeliveryAsync's write does. A race rarely
    // lands a firing inside it, so the test holds one open: the firing must wait for it, then see the failure it committed.
    [Fact]
    [Trait("Req", "INV-409")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task AFiring_WaitsForASendOutcomeInFlight_AndDecidesOnTheFailureItCommitted()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var opener = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 10);
        await using var outcome = await db.OpenAsync();
        await using var transaction = await outcome.BeginTransactionAsync(Ct);
        await ExecuteAsync(outcome, transaction, Invariant(
            $"""
            SELECT node FROM bellhop.notification_lease WHERE id = 1 AND token = '{lease.Token}' FOR SHARE;
            UPDATE bellhop.notification_deliveries SET state = {(int)NotificationDeliveryState.Failed}, attempts = 5, updated_at = now() WHERE id = {opener.Id};
            """));

        var firing = Task.Run(() => store.CreateRuleNotificationDeliveryAsync(lease.Token, NotificationCooldownStoreChecks.Firing("a", 10), Ct), Ct);
        await WaitForLockWaitAsync(db, "the firing waits for the send outcome that holds the lease row");
        firing.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync(Ct);

        NotificationCooldownStoreChecks.Kind((await firing)!).Should().Be(
            NotificationCooldownStoreChecks.Pending, "the firing decided once the failure had committed, and the failure closed a's subject cooldown");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-31")]
    public async Task ADigestPass_WaitsForASendOutcomeInFlight_AndEndsTheRuleCooldownItsSendLetEnd()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        var opener = await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", cap: 1);
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", cap: 1);
        await PassTime(db)(NotificationCooldownStoreChecks.Cooldown);
        await using var outcome = await db.OpenAsync();
        await using var transaction = await outcome.BeginTransactionAsync(Ct);
        await ExecuteAsync(outcome, transaction, Invariant(
            $"""
            SELECT node FROM bellhop.notification_lease WHERE id = 1 AND token = '{lease.Token}' FOR SHARE;
            UPDATE bellhop.notification_deliveries SET state = {(int)NotificationDeliveryState.Sent}, attempts = 1, updated_at = now() WHERE id = {opener.Id};
            """));

        var pass = Task.Run(() => store.CreateNotificationDigestsAsync(lease.Token, Ct), Ct);
        await WaitForLockWaitAsync(db, "the digest pass waits for the send outcome that holds the lease row");
        pass.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync(Ct);

        var digest = (await pass).Should().ContainSingle("the pass decided once the send had committed, and nothing created in the rule cooldown was pending").Subject;
        NotificationCooldownStoreChecks.ExpectDigest(digest, NotificationCooldownStoreChecks.RuleName, 1, 1, "b");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-31")]
    public async Task ADigestPass_RemovesTheRuleCooldownsItEnded_AndKeepsTheOpenOnes()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var lease = await NotificationCooldownStoreChecks.TakeAsync(store);
        await NotificationCooldownStoreChecks.SendAsync(store, lease, (await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "ended")).Id);
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "b", 1, "ended");
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "still-pending");
        await NotificationCooldownStoreChecks.SendAsync(store, lease, (await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "nothing-capped")).Id);
        await PassTime(db)(NotificationCooldownStoreChecks.Cooldown);
        await NotificationCooldownStoreChecks.FireAsync(store, lease, "a", 1, "open");
        (await RuleCooldownsAsync(db)).Should().Equal("ended", "nothing-capped", "open", "still-pending");

        (await NotificationCooldownStoreChecks.DigestsAsync(store, lease)).Select(d => d.Rule).Should().Equal(["ended"], "only the ended one capped something");

        (await RuleCooldownsAsync(db)).Should().Equal(["open", "still-pending"], "an ended rule cooldown's row goes, with or without a digest");
    }

    private static async Task<IReadOnlyList<string>> RuleCooldownsAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT rule FROM bellhop.notification_rule_cooldowns ORDER BY rule", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rules = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rules.Add(reader.GetString(0));
        }

        return rules;
    }

    private static Task WaitForLockWaitAsync(TestDatabase db, string what) =>
        Polling.UntilAsync(
            async () => await db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            what,
            TimeSpan.FromSeconds(10));

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static string Invariant(FormattableString sql) => sql.ToString(CultureInfo.InvariantCulture);

    // Every stored time of the schema moves back by the span and a second more, as the database's clock can step back a
    // little between statements: each cooldown, due time and lease the database decides with now() has that much longer
    // behind it.
    private static Func<TimeSpan, Task> PassTime(TestDatabase db) => span =>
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
}
