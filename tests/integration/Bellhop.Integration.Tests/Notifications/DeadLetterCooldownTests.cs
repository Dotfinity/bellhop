using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The cooldowns and the cap of a rule that watches dead-lettering, end to end on a combined worker and alerts node that
/// holds the lease, sending through a webhook on the loopback address, on one fake clock: a job dead-lettered again
/// within its subject cooldown is suppressed, a delivery still being retried keeps its cooldowns open, a failed one
/// closes its subject's, and the deliveries past the cap are listed in one digest sent when the rule cooldown ends.
/// </summary>
public sealed class DeadLetterCooldownTests
{
    private const string _rule = DeadLetterAlerts.Rule;

    private static readonly TimeSpan _tenMinutes = TimeSpan.FromMinutes(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-400")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-12")]
    public async Task ASyncCrmJobDeadLetteredTwice2MinutesApart_UnderA10MinuteCooldown_IsSentOnce_AndSuppressedOnce()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(cooldown: _tenMinutes)), observed: true);
        var id = await node.EnqueueSyncCrmAsync();

        await lifecycle.DeadLetterAsync(node, id);
        await lifecycle.RunUntilFiredAsync(id);
        var first = node.Created().Should().ContainSingle().Subject;
        first.State.Should().Be(NotificationDeliveryState.Pending, "step 1: the first dead-letter's delivery is pending");
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(first.Id).State == NotificationDeliveryState.Sent, "the first delivery was sent", TimeSpan.FromMinutes(1));

        await lifecycle.RunUntilAsync(() => lifecycle.Now >= first.CreatedAt + TimeSpan.FromMinutes(2), "two minutes passed", TimeSpan.FromMinutes(3));
        await node.RequeueAsync(id);
        await lifecycle.DeadLetterAsync(node, id);
        await lifecycle.RunUntilFiredAsync(id, 2);
        await lifecycle.RunAsync(TimeSpan.FromMinutes(1));

        var second = node.Created()[1];
        (second.Subject, second.State, second.IsCapped).Should().Be((id.Value, NotificationDeliveryState.Suppressed, false), "step 3: suppressed as a duplicate");
        (second.CreatedAt - first.CreatedAt).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(2)).And.BeLessThan(_tenMinutes);
        lifecycle.DeliveriesFor(id).Select(d => d.State).Should().Equal(NotificationDeliveryState.Sent, NotificationDeliveryState.Suppressed);
        var call = webhook.Calls.Should().ContainSingle("exactly one delivery was sent").Subject;
        (call.DeliveryId, call.Rule, call.Subject, call.IsTest, call.IsDigest).Should().Be((first.Id, _rule, id.Value, false, false));
    }

    [Fact]
    [Trait("Req", "SCN-400")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public async Task TwoSyncCrmJobsDeadLettered2MinutesApart_AreTwoSubjects_SoBothDeliveriesAreSent_AsTheSubjectIsTheJobAndNotItsName()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(cooldown: _tenMinutes)), observed: true);
        var firstJob = await node.EnqueueSyncCrmAsync();
        await lifecycle.DeadLetterAsync(node, firstJob);
        await lifecycle.RunUntilFiredAsync(firstJob);
        var first = node.Created().Single();

        await lifecycle.RunUntilAsync(() => lifecycle.Now >= first.CreatedAt + TimeSpan.FromMinutes(2), "two minutes passed", TimeSpan.FromMinutes(3));
        var secondJob = await node.EnqueueSyncCrmAsync();
        await lifecycle.DeadLetterAsync(node, secondJob);
        await lifecycle.RunUntilFiredAsync(secondJob);
        await lifecycle.RunUntilAsync(() => webhook.Calls.Count == 2, "both deliveries were sent", TimeSpan.FromMinutes(1));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(1));

        lifecycle.Store.Job(firstJob).Name.Should().Be(lifecycle.Store.Job(secondJob).Name).And.Be("sync-crm");
        node.Created().Select(d => (d.Subject, d.State)).Should().Equal(
            (firstJob.Value, NotificationDeliveryState.Pending), (secondJob.Value, NotificationDeliveryState.Pending));
        webhook.Calls.Select(c => c.Subject).Should().Equal(firstJob.Value, secondJob.Value);
    }

    [Fact]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "TECH-12")]
    public async Task ADeliveryRetriedPastItsCooldown_KeepsBothCooldownsOpen_SoARepeatIsSuppressedAndNoDigestComes_UntilItIsSent()
    {
        var cooldown = TimeSpan.FromMinutes(5);
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var accepting = false;
        webhook.Answer = (_, e) => e.RespondAsync(Volatile.Read(ref accepting) ? 200 : 500);
        var node = await lifecycle.StartCombinedAsync(
            DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(cooldown: cooldown)),
            configuration: new Dictionary<string, string?> { ["Bellhop:NotificationMaxDeliveriesPerCooldown"] = "1" },
            observed: true);

        var retried = await node.EnqueueSyncCrmAsync();
        await lifecycle.DeadLetterAsync(node, retried);
        await lifecycle.RunUntilFiredAsync(retried);
        var first = node.Created().Single();
        var capped = await node.EnqueueSyncCrmAsync();
        await lifecycle.DeadLetterAsync(node, capped);
        await lifecycle.RunUntilFiredAsync(capped);
        node.Created()[1].Should().Match<NotificationDelivery>(d => d.Subject == capped.Value && d.State == NotificationDeliveryState.Suppressed && d.IsCapped);

        await lifecycle.RunUntilAsync(() => lifecycle.Now >= first.CreatedAt + cooldown + TimeSpan.FromSeconds(30), "the cooldown's length passed", TimeSpan.FromMinutes(6));
        lifecycle.Delivery(first.Id).State.Should().Be(NotificationDeliveryState.Pending, "the channel rejected every attempt so far");
        await node.RequeueAsync(retried);
        await lifecycle.DeadLetterAsync(node, retried);
        await lifecycle.RunUntilFiredAsync(retried, 2);
        await lifecycle.RunPassesAsync(2);

        node.Created()[2].Should().Match<NotificationDelivery>(d => d.Subject == retried.Value && d.State == NotificationDeliveryState.Suppressed && !d.IsCapped,
            "the subject cooldown stays open while its delivery is pending");
        lifecycle.Deliveries().Should().NotContain(d => d.IsDigest, "the rule cooldown stays open while a delivery created in it is pending");
        node.Logged("NotificationDigestCreated").Should().BeEmpty();

        Volatile.Write(ref accepting, true);
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(first.Id).State == NotificationDeliveryState.Sent, "the retried delivery was sent", TimeSpan.FromMinutes(10));
        var sentAt = lifecycle.Delivery(first.Id).UpdatedAt;
        await lifecycle.RunUntilAsync(() => lifecycle.Deliveries().Any(d => d.IsDigest), "the rule cooldown's digest was created", TimeSpan.FromMinutes(1));

        var digest = lifecycle.Deliveries().Single(d => d.IsDigest);
        digest.CreatedAt.Should().BeOnOrAfter(sentAt, "the rule cooldown ended only once its last pending delivery was sent");
        digest.Digest!.Subjects.Should().Equal(capped.Value);
        (digest.CreatedAt - first.CreatedAt).Should().BeGreaterThan(cooldown);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(digest.Id).State == NotificationDeliveryState.Sent, "the digest was sent", TimeSpan.FromMinutes(1));
        await node.RequeueAsync(retried);
        await lifecycle.DeadLetterAsync(node, retried);
        await lifecycle.RunUntilFiredAsync(retried, 3);

        node.Created()[3].Should().Match<NotificationDelivery>(d => d.Subject == retried.Value && d.State == NotificationDeliveryState.Pending,
            "both cooldowns ended once the delivery was sent after their length");
    }

    [Fact]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "TECH-12")]
    public async Task ADeliveryFailedAfterNotificationMaxAttempts_ClosesItsSubjectCooldownAtOnce_ButStillCountsTowardsTheCap()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        var node = await lifecycle.StartCombinedAsync(
            DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(cooldown: _tenMinutes)),
            o => o.NotificationMaxAttempts = 2,
            new Dictionary<string, string?> { ["Bellhop:NotificationMaxDeliveriesPerCooldown"] = "2" },
            observed: true);
        var id = await node.EnqueueSyncCrmAsync();
        await lifecycle.DeadLetterAsync(node, id);
        await lifecycle.RunUntilFiredAsync(id);
        var failed = node.Created().Single();
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(failed.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromMinutes(1));

        await node.RequeueAsync(id);
        await lifecycle.DeadLetterAsync(node, id);
        await lifecycle.RunUntilFiredAsync(id, 2);
        var other = await node.EnqueueSyncCrmAsync();
        await lifecycle.DeadLetterAsync(node, other);
        await lifecycle.RunUntilFiredAsync(other);

        var (again, capped) = (node.Created()[1], node.Created()[2]);
        (again.CreatedAt - failed.CreatedAt).Should().BeLessThan(_tenMinutes, "the repeat came within the subject cooldown's length");
        (again.Subject, again.State).Should().Be((id.Value, NotificationDeliveryState.Pending), "a failed delivery closes its subject cooldown");
        (capped.Subject, capped.State, capped.IsCapped).Should().Be(
            (other.Value, NotificationDeliveryState.Suppressed, true), "the failed delivery still counts towards the cap of 2 in its rule cooldown");
        lifecycle.Delivery(failed.Id).Should().Match<NotificationDelivery>(d => d.State == NotificationDeliveryState.Failed && d.Attempts == 2);
    }

    public static TheoryData<int?> Caps => new() { 3, (int?)null };

    /// <param name="configured">The configured cap; null leaves it out, for the default of 10.</param>
    [Theory]
    [Trait("Req", "REQ-413")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(Caps))]
    public async Task MoreDeadLettersThanTheCapWithinOneCooldown_SendTheCapsWorth_AndOneDigestNamingTheRest_WhileTestDeliveriesAreSentAndNotCounted(int? configured)
    {
        var cap = configured ?? 10;
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartCombinedAsync(
            DeadLetterAlerts.Alerts(webhook),
            configuration: configured is null ? null : new Dictionary<string, string?> { ["Bellhop:NotificationMaxDeliveriesPerCooldown"] = configured.Value.ToString(CultureInfo.InvariantCulture) },
            observed: true);
        var before = await TestDeliveryAsync(lifecycle);

        var jobs = new List<JobId>();
        for (var i = 0; i < cap + 2; i++)
        {
            jobs.Add(await node.EnqueueSyncCrmAsync());
        }

        await lifecycle.RunClaimsAsync(node);
        await Eventually.Async(() => jobs.TrueForAll(node.Observer().DeadLettered.Contains), "every job was dead-lettered");
        await lifecycle.RunUntilAsync(() => node.Created().Count == jobs.Count, "every dead-letter fired the rule", TimeSpan.FromMinutes(1));
        var created = node.Created();
        var pending = created.Where(d => d.State == NotificationDeliveryState.Pending).ToList();
        var capped = created.Where(d => d.IsCapped).ToList();
        (pending.Count, capped.Count).Should().Be((cap, 2));
        capped.Should().OnlyContain(d => d.State == NotificationDeliveryState.Suppressed);
        var during = await TestDeliveryAsync(lifecycle);
        node.Logged("NotificationDigestCreated").Should().BeEmpty();

        var opened = pending.Min(d => d.CreatedAt);
        await lifecycle.RunUntilAsync(() => lifecycle.Deliveries().Any(d => d.IsDigest), "the digest was created", TimeSpan.FromMinutes(11));
        var digest = lifecycle.Deliveries().Single(d => d.IsDigest);
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(digest.Id).State == NotificationDeliveryState.Sent, "the digest was sent", TimeSpan.FromMinutes(1));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(1));

        digest.CreatedAt.Should().BeOnOrAfter(opened + NotificationRule.DefaultCooldown, "the digest comes when the rule cooldown ends");
        (digest.Rule, digest.Subject, digest.Digest!.SuppressedDeliveries, digest.Digest.SuppressedSubjects).Should().Be((_rule, NotificationDelivery.DigestSubject, 2, 2));
        digest.Digest.Subjects.Should().Equal(capped.Select(d => d.Subject));
        var logged = node.Logged("NotificationDigestCreated").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("DeliveryId"), logged.Value("SuppressedDeliveries"), logged.Value("SuppressedSubjects"))
            .Should().Be((1076, LogLevel.Information, (object?)digest.Id, (object?)2, (object?)2));

        var calls = webhook.Calls.ToList();
        calls.Where(c => !c.IsTest && !c.IsDigest).Select(c => c.DeliveryId).Should().BeEquivalentTo(pending.Select(d => d.Id), "the cap's worth was sent");
        calls.Where(c => c.IsTest).Select(c => c.DeliveryId).Should().Equal([before.Id, during.Id], "test deliveries are sent whatever the cap");
        var sentDigest = calls.Should().ContainSingle(c => c.IsDigest).Subject;
        (sentDigest.DeliveryId, sentDigest.Rule, sentDigest.Subject).Should().Be((digest.Id, _rule, NotificationDelivery.DigestSubject));
        sentDigest.Message.Should().StartWith("Bellhop alert digest").And.ContainAll(capped.Select(d => d.Subject));
    }

    /// <summary>Presses 'send test' for the rule, and waits until the test delivery was sent.</summary>
    private static async Task<NotificationDelivery> TestDeliveryAsync(AlertsLifecycle lifecycle)
    {
        var requested = (await lifecycle.Store.RequestNotificationTestAsync(_rule, "dashboard-node", Ct))!;
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(requested.Id).State == NotificationDeliveryState.Sent, "the test delivery was sent", TimeSpan.FromMinutes(1));
        return requested;
    }
}
