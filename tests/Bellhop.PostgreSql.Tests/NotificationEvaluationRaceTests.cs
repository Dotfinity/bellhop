using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's rule evaluations as the lease moves between alerts nodes, with the checks shared with the
/// in-memory store (<see cref="NotificationEvaluationRaceChecks"/>, <see cref="AlertEventsPropertyRun"/>), on short real
/// leases whose end is made by moving the stored times back. Also what only this store has: events are positioned by
/// their inserting transaction, read only below the server's transaction horizon, so an event whose transaction is still
/// open when a later one committed is neither passed nor alerted out of order, and a version that starts while such a
/// transaction is open owes its event.
/// </summary>
public sealed class NotificationEvaluationRaceTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-406")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-400")]
    public async Task ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothing()
    {
        await using var s = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationRaceChecks.ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothingAsync(s);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-403")]
    public async Task TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnce()
    {
        await using var s = await PostgresEvaluationStore.CreateAsync(server);
        await NotificationEvaluationRaceChecks.TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnceAsync(s, rounds: 12);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    public async Task EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnce()
    {
        await using var s = await PostgresEvaluationStore.CreateAsync(server);
        var other = await s.NamespaceAsync(StoreNamespace.Default);
        await NotificationEvaluationRaceChecks.EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnceAsync(s, [s.Store, other], rounds: 15);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-411")]
    public async Task ARandomRunOfHandoversPausesCrashesAndRuleEdits_DeliversEachEventOncePerName_AndEverythingAVersionOwesOnceItIsConfiguredForGood()
    {
        var seen = new Dictionary<string, int>();
        for (var seed = 0; seed < 4; seed++)
        {
            await using var s = await PostgresEvaluationStore.CreateAsync(server);
            await AlertEventsPropertyRun.RunAsync(s, seed, 80, seen);
        }

        var summary = string.Join(", ", seen.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}: {m.Value}"));
        foreach (var move in new[] { "refused for its token", "version started", "page full", "dead-lettered again", "paused past the lease" })
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThan(0, "the run must exercise \"{0}\" ({1})", move, summary);
        }

        seen.GetValueOrDefault("owed and delivered").Should().BeGreaterThan(20, summary);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    public async Task AnEventInATransactionStillOpenWhenALaterOneCommitted_IsNotPassed_AndBothAreAlertedInTheirOrderOnceItCommits()
    {
        await using var s = await PostgresEvaluationStore.CreateAsync(server);
        var lease = await s.LeaseAsync();
        var rule = NotificationEvaluationStoreChecks.DeadLetters();
        await s.StartAsync(lease, rule);
        var first = await EvaluationStore.CreateAsync(s.Store);

        await using var connection = await s.Db.OpenAsync();
        await using var open = await connection.BeginTransactionAsync(Ct);
        await DeadLetterInAsync(open, first);
        var second = await EvaluationStore.DeadLetterAsync(s.Store);
        (await TransitionIdAsync(s, second)).Should().BeGreaterThan(await TransitionIdAsync(s, first, open), "the open transaction drew its row's id first");

        var whileOpen = await s.Store.EvaluateNotificationRuleAsync(lease.Token, EvaluationStore.Evaluation(rule), Ct);
        whileOpen!.Deliveries.Should().BeEmpty("the horizon is held at the open transaction, below the committed dead-letter of job {0}", second);
        await open.CommitAsync(Ct);

        var after = await s.EvaluateAsync(lease, rule);
        EvaluationStore.Subjects(after).Should().Equal([first.Value, second.Value], "the event of the transaction that began first is not lost, and comes first");
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-412")]
    public async Task AVersionThatStartsWhileAnEventsTransactionIsOpen_OwesThatEvent_ButNotOneCommittedBeforeItsStart()
    {
        await using var s = await PostgresEvaluationStore.CreateAsync(server);
        var lease = await s.LeaseAsync();
        var rule = NotificationEvaluationStoreChecks.DeadLetters();
        await EvaluationStore.DeadLetterAsync(s.Store);
        var inOpen = await EvaluationStore.CreateAsync(s.Store);
        await s.SettleAsync();

        await using var connection = await s.Db.OpenAsync();
        await using var open = await connection.BeginTransactionAsync(Ct);
        await DeadLetterInAsync(open, inOpen);
        var started = await s.Store.EvaluateNotificationRuleAsync(lease.Token, EvaluationStore.Evaluation(rule), Ct);
        (started!.Started, started.Deliveries.Count).Should().Be((true, 0));
        await open.CommitAsync(Ct);

        EvaluationStore.Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(
            [inOpen.Value], "the version started at the horizon its open transaction held, so the dead-letter it committed is after the start");
    }

    // Dead-letters the enqueued job in the caller's transaction, as a worker's failure write would, leaving it open.
    private static async Task DeadLetterInAsync(Npgsql.NpgsqlTransaction transaction, JobId id)
    {
        var number = long.Parse(id.Value, CultureInfo.InvariantCulture);
        await using var command = new Npgsql.NpgsqlCommand(
            string.Create(
                CultureInfo.InvariantCulture,
                $"""
                UPDATE bellhop.jobs SET state = {(int)JobState.DeadLettered} WHERE id = {number};
                INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
                VALUES ({number}, {(int)JobState.Processing}, {(int)JobState.DeadLettered}, now(), 'runner', {(int)JobTransitionReason.AttemptsExhausted});
                """),
            transaction.Connection,
            transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> TransitionIdAsync(PostgresEvaluationStore s, JobId id, Npgsql.NpgsqlTransaction? transaction = null)
    {
        var sql = $"SELECT max(id) FROM bellhop.job_transitions WHERE job_id = {long.Parse(id.Value, CultureInfo.InvariantCulture)} AND to_state = {(int)JobState.DeadLettered}";
        if (transaction is null)
        {
            return await s.Db.ScalarAsync<long>(sql);
        }

        await using var command = new Npgsql.NpgsqlCommand(sql, transaction.Connection, transaction);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
