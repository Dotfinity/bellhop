using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store's rule evaluations as the lease moves between alerts nodes: it runs the conformance suite's
/// <see cref="NotificationEvaluationRaceConformance"/>, each test on a database of its own. Also what only this store
/// has: events are positioned by their inserting transaction, read only below the server's transaction horizon, so an
/// event whose transaction is still open when a later one committed is neither passed nor alerted out of order, and a
/// version that starts while such a transaction is open owes its event.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class NotificationEvaluationRaceTests(PostgresServer server) : NotificationEvaluationRaceConformance
{
    // Each step of a random run evaluates rules on the database, so it runs fewer random runs than the suite asks.
    protected override int RandomRuns => 4;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    public async Task AnEventInATransactionStillOpenWhenALaterOneCommitted_IsNotPassed_AndBothAreAlertedInTheirOrderOnceItCommits()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceEvaluationStore(postgres);
        var lease = await s.LeaseAsync();
        var rule = NotificationEvaluationStoreChecks.DeadLetters();
        await s.StartAsync(lease, rule);
        var first = await EvaluationStore.CreateAsync(s.Store);

        await using var connection = await postgres.Db.OpenAsync();
        await using var open = await connection.BeginTransactionAsync(Ct);
        await DeadLetterInAsync(open, first);
        var second = await EvaluationStore.DeadLetterAsync(s.Store);
        (await TransitionIdAsync(postgres.Db, second)).Should().BeGreaterThan(await TransitionIdAsync(postgres.Db, first, open), "the open transaction drew its row's id first");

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
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceEvaluationStore(postgres);
        var lease = await s.LeaseAsync();
        var rule = NotificationEvaluationStoreChecks.DeadLetters();
        await EvaluationStore.DeadLetterAsync(s.Store);
        var inOpen = await EvaluationStore.CreateAsync(s.Store);
        await s.SettleAsync();

        await using var connection = await postgres.Db.OpenAsync();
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

    private static async Task<long> TransitionIdAsync(TestDatabase db, JobId id, Npgsql.NpgsqlTransaction? transaction = null)
    {
        var sql = $"SELECT max(id) FROM bellhop.job_transitions WHERE job_id = {long.Parse(id.Value, CultureInfo.InvariantCulture)} AND to_state = {(int)JobState.DeadLettered}";
        if (transaction is null)
        {
            return await db.ScalarAsync<long>(sql);
        }

        await using var command = new Npgsql.NpgsqlCommand(sql, transaction.Connection, transaction);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
