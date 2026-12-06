using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// The throttle-starvation alert judges each key at its limit from the key's own set of waiting jobs, so it reads no
/// job of another key and finds a starved key however many jobs of other keys waited longer.
/// </summary>
public sealed class ThrottleStarvationReadTests(RedisServer server) : RedisTest(server)
{
    private const string _queue = "default";

    // More older jobs of no key than the enqueued set's read of the earlier design took, 10,000.
    private const int _older = 10_200;

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-66")]
    public async Task AKeyAtItsLimit_IsStarvedFromItsOwnWaitingJobs_BehindAnyNumberOfOlderJobs_ReadingNoOtherJob()
    {
        var store = Scope.CreateStore();
        for (var created = 0; created < _older; created += 500)
        {
            await store.CreateJobsAsync([.. Enumerable.Range(0, Math.Min(500, _older - created)).Select(_ => new NewJob("PlainJob", "{}", _queue))], "client", Ct);
        }

        var holder = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, concurrencyKey: "mutex"), "client", Ct)).JobId;
        (await store.ClaimJobByIdAsync(holder, "runner", TimeSpan.FromDays(1), Ct)).Claimed.Should().NotBeNull();
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, concurrencyKey: "mutex"), "client", Ct);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, concurrencyKey: "free"), "client", Ct);
        Scope.PassTime(TimeSpan.FromMinutes(2));
        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromDays(1), Ct))!;
        var evaluation = new NotificationEvaluation
        {
            Rule = new NotificationRule { Name = "throttles", Trigger = NotificationTrigger.ThrottleStarved, Channel = "ops", Tolerance = TimeSpan.FromMinutes(1) },
            MaxDeliveriesPerCooldown = 1000,
            NodeLostAfter = TimeSpan.FromMinutes(5),
            MaxFirings = 1000,
        };

        NotificationEvaluationResult? result = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => result = await store.EvaluateNotificationRuleAsync(lease.Token, evaluation, Ct));

        result!.Deliveries.Select(d => d.Subject).Should().Equal(["mutex"], "mutex's job waited past the tolerance behind its holder; free has no holder");
        var sent = CallRecording.Sent(lines);
        sent.Where(l => l.Arguments.Count > 1 && l.Arguments[1] == store.Keys.Enqueued.ToString()).Should().BeEmpty("the alert reads no set of every enqueued job");
        sent.Select(l => l.Command).Should().NotContain(["HMGET", "HGET", "KEYS", "SCAN"], "with no queue paused, the alert reads no job");
        sent.Where(l => l.Command == "ZRANGEBYSCORE" && l.Arguments[1] == store.Keys.ConcurrencyWaiting("mutex").ToString())
            .Should().ContainSingle().Which.Should().Match<MonitorLine>(l => CallRecording.Limit(l) == 1, "one entry decides");
    }
}
