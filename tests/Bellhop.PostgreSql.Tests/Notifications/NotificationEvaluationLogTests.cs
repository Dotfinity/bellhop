using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.Notifications;

/// <summary>
/// What the PostgreSQL store logs as it evaluates rules, where the transaction ids and the failure-rate counts it relies
/// on can fall out of step with the server: stored event positions ahead of every transaction the server runs (a
/// database restored into another cluster), and failure-rate counts that fall behind the transitions and catch up.
/// </summary>
public sealed class NotificationEvaluationLogTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task AVersionWhosePositionIsAheadOfTheServersTransactions_KeepsIt_AlertsNothing_AndLogsItOncePerVersion()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await using var postgres = await PostgresConformanceStore.CreateAsync(server, factory);
        var s = new ConformanceEvaluationStore(postgres);
        var lease = await s.LeaseAsync();
        var rules = new[] { NotificationEvaluationStoreChecks.DeadLetters(), NotificationEvaluationStoreChecks.DeadLetters("other") };
        foreach (var rule in rules)
        {
            await s.StartAsync(lease, rule);
        }

        // As in a database restored into a cluster whose transaction ids are far lower.
        await postgres.Db.ExecuteAsync("UPDATE bellhop.notification_rule_versions SET events_xact = events_xact + 1000000000");
        var ahead = await postgres.Db.ScalarAsync<long>("SELECT events_xact FROM bellhop.notification_rule_versions WHERE rule = 'dead-letters'");
        var dead = await EvaluationStore.DeadLetterAsync(s.Store);

        for (var call = 0; call < 3; call++)
        {
            foreach (var rule in rules)
            {
                (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("call {0}: job {1} is below the stored position", call, dead);
            }
        }

        var logged = logs.Entries.Where(e => e.EventId.Name == "NotificationEventPositionsAhead").ToList();
        logged.Select(e => e.Value("Rule")).Should().BeEquivalentTo(["dead-letters", "other"], "once for each version, however often it is evaluated");
        logged.Should().OnlyContain(e => e.Level == LogLevel.Error && e.EventId.Id == 4003 && (long)e.Value("Horizon")! < (long)e.Value("Position")!);
        logged.Single(e => (string?)e.Value("Rule") == "dead-letters").Value("Position").Should().Be(ahead);
        (await postgres.Db.ScalarAsync<long>("SELECT events_xact FROM bellhop.notification_rule_versions WHERE rule = 'dead-letters'"))
            .Should().Be(ahead, "the position is kept, so nothing below it is alerted twice");
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task FailureRateCountsThatFallBehindTheTransitions_AreLoggedOnce_AndTheirCatchUpOnce()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await using var postgres = await PostgresConformanceStore.CreateAsync(server, factory);
        var s = new ConformanceEvaluationStore(postgres);
        var lease = await s.LeaseAsync();
        var rule = NotificationConditionStoreChecks.Rate(0.5, TimeSpan.FromMinutes(30));
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("the counting starts here");
        var job = await EvaluationStore.CreateAsync(s.Store);

        // More transitions than two evaluations count, written in bulk: two full evaluations, then one that catches up.
        await postgres.Db.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT {long.Parse(job.Value, CultureInfo.InvariantCulture)}, 2, 3, now(), 'runner', 3 FROM generate_series(1, 65000)
            """));

        var logged = new List<(int Behind, int CaughtUp)>();
        for (var call = 0; call < 4; call++)
        {
            await s.EvaluateAsync(lease, rule);
            logged.Add((Count(logs, "NotificationRatesBehind"), Count(logs, "NotificationRatesCaughtUp")));
        }

        logged.Should().Equal([(1, 0), (1, 0), (1, 1), (1, 1)], "falling behind and catching up are each logged once");
        var behind = logs.Entries.Single(e => e.EventId.Name == "NotificationRatesBehind");
        (behind.Level, behind.EventId.Id, behind.Value("Transitions")).Should().Be((LogLevel.Warning, 4004, (object?)30_000));
        logs.Entries.Single(e => e.EventId.Name == "NotificationRatesCaughtUp").EventId.Id.Should().Be(4005);
    }

    private static int Count(CapturingLoggerProvider logs, string name) => logs.Entries.Count(e => e.EventId.Name == name);
}
