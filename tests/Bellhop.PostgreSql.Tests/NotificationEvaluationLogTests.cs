using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests;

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
        await using var s = await PostgresEvaluationStore.CreateAsync(server, factory);
        var lease = await s.LeaseAsync();
        var rules = new[] { NotificationEvaluationStoreChecks.DeadLetters(), NotificationEvaluationStoreChecks.DeadLetters("other") };
        foreach (var rule in rules)
        {
            await s.StartAsync(lease, rule);
        }

        // As in a database restored into a cluster whose transaction ids are far lower.
        await s.Db.ExecuteAsync("UPDATE bellhop.notification_rule_versions SET events_xact = events_xact + 1000000000");
        var ahead = await s.Db.ScalarAsync<long>("SELECT events_xact FROM bellhop.notification_rule_versions WHERE rule = 'dead-letters'");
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
        (await s.Db.ScalarAsync<long>("SELECT events_xact FROM bellhop.notification_rule_versions WHERE rule = 'dead-letters'"))
            .Should().Be(ahead, "the position is kept, so nothing below it is alerted twice");
    }
}
