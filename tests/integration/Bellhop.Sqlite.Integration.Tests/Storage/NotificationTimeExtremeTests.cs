using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// The SQLite store's notification writes with its clock at the ends of the representable times. A firing whose
/// cooldown would end past the latest time is refused before anything is written, as SQLite would turn the overflowing
/// sum into a real; a window, tolerance or lost-node age reaching back past the earliest time starts at it instead.
/// </summary>
public sealed class NotificationTimeExtremeTests
{
    private const string _node = "a1";

    private const string _deliveriesAndCooldowns = """
        SELECT (SELECT count(*) FROM "bellhop_notification_deliveries") || ','
            || (SELECT count(*) FROM "bellhop_notification_rule_cooldowns")
        """;

    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-42")]
    public async Task ARuleFiringATickBeforeTheLatestTime_ThrowsArgumentOutOfRange_AndWritesNoDeliveryOrCooldown()
    {
        await using var db = SqliteTestDatabase.Create();
        var (store, clock, lease) = await LeasedStoreAsync(db, DateTimeOffset.MaxValue - _day);
        clock.Advance(_day - TimeSpan.FromTicks(1));
        var firing = new NotificationFiring { Rule = "dead-letters", Subject = "job-1", Cooldown = TimeSpan.FromMinutes(10), MaxDeliveriesPerCooldown = 5 };

        await FluentActions.Awaiting(() => store.CreateRuleNotificationDeliveryAsync(lease.Token, firing, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("firing");

        (await db.ReadAsync(_deliveriesAndCooldowns)).Should().Equal(["0,0"]);
    }

    [Fact]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-42")]
    public async Task AnEvaluationThatFiresATickBeforeTheLatestTime_ThrowsArgumentOutOfRange_AndWritesNoDeliveryOrCooldown()
    {
        await using var db = SqliteTestDatabase.Create();
        var (store, clock, lease) = await LeasedStoreAsync(db, DateTimeOffset.MaxValue - _day);
        var rule = new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" };
        (await store.EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule), Ct))!.Started.Should().BeTrue();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{\"To\":\"p\",\"Count\":1}", "default", maxAttempts: 1), "client", Ct)).JobId;
        var claim = (await store.ClaimJobByIdAsync(id, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        (await store.MarkJobFailedAsync(
            id, claim.LeaseToken, "runner", new JobFailure("System.Exception", "failed", "trace"), null, JobTransitionReason.AttemptsExhausted, null, Ct))
            .Should().NotBeNull();
        clock.Advance(_day - TimeSpan.FromTicks(1));

        await FluentActions.Awaiting(() => store.EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("firing");

        (await db.ReadAsync(_deliveriesAndCooldowns)).Should().Equal(["0,0"], "the evaluation's write rolled back whole");
    }

    // Each reaches back further than the store's time from the earliest time: the window and tolerances 5 to 10
    // minutes, the lost-node age 5 minutes, from a minute after it.
    [Theory]
    [Trait("Req", "TECH-12")]
    [Trait("Req", "TECH-42")]
    [InlineData(NotificationTrigger.FailureRate)]
    [InlineData(NotificationTrigger.RecurringLate)]
    [InlineData(NotificationTrigger.ThrottleStarved)]
    [InlineData(NotificationTrigger.NodeLost)]
    public async Task EvaluatingAMinuteAfterTheEarliestTime_ReachingBackPastIt_FiresNothing_WithoutThrowing(NotificationTrigger trigger)
    {
        await using var db = SqliteTestDatabase.Create();
        var (store, _, lease) = await LeasedStoreAsync(db, DateTimeOffset.MinValue + TimeSpan.FromMinutes(1));
        var rule = trigger switch
        {
            NotificationTrigger.FailureRate => new NotificationRule { Name = "rate", Trigger = trigger, Channel = "ops", Threshold = 0.5, Window = TimeSpan.FromMinutes(10) },
            NotificationTrigger.NodeLost => new NotificationRule { Name = "nodes", Trigger = trigger, Channel = "ops" },
            _ => new NotificationRule { Name = "late", Trigger = trigger, Channel = "ops", Tolerance = TimeSpan.FromMinutes(5) },
        };

        var first = await store.EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule), Ct);
        var second = await store.EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule), Ct);

        first!.Deliveries.Should().BeEmpty();
        second!.Deliveries.Should().BeEmpty();
    }

    private static NotificationEvaluation Evaluation(NotificationRule rule) => new()
    {
        Rule = rule,
        MaxDeliveriesPerCooldown = 1000,
        NodeLostAfter = TimeSpan.FromMinutes(5),
        MaxFirings = 1000,
    };

    // The lease lasts a day, so taken a day before the latest time it ends at it, and is still held a tick before it.
    private static async Task<(SqliteJobStore Store, FakeTimeProvider Clock, NotificationLease Lease)> LeasedStoreAsync(
        SqliteTestDatabase db, DateTimeOffset start)
    {
        var clock = new FakeTimeProvider(start);
        var store = db.CreateStore(clock: clock);
        await store.MigrateAsync(Ct);
        var lease = await store.TakeNotificationLeaseAsync(_node, _day, Ct);
        lease.Should().NotBeNull();
        return (store, clock, lease!);
    }
}
