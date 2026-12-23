using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Notifications;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The deliveries <c>GET {path}/api/notifications</c> lists: the 50 newest of any state and the 50 newest failed ones,
/// newest first, each with how sending it went, so a failure stays listed after newer deliveries push it out; a state a
/// newer node wrote as unknown; and neither the lease's token nor a webhook's URL in any answer.
/// </summary>
public sealed class DashboardNotificationDeliveriesTests
{
    private const string _rule = "dead-letters";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-410")]
    public async Task EachDelivery_IsListedNewestFirst_WithItsState_AndOnlyTheFailedOnes_AreListedInFailed()
    {
        await using var app = await NotificationApp.StartAsync();
        var minute = TimeSpan.FromMinutes(1);
        var seeded = await NotificationSeed.AsHolderAsync(app.Store, async token =>
        {
            var pending = await RuleFirings.FireAsync(app.Store, token, "job-1", _rule);
            app.Clock.Advance(minute);
            var failed = await RuleFirings.FireAsync(app.Store, token, "job-2", _rule);
            app.Clock.Advance(minute);
            failed = await NotificationSeed.WriteAsync(app.Store, token, failed.Id, NotificationDeliveryState.Failed, 5, "The channel answered 503.");
            var capped = await RuleFirings.FireAllAsync(app.Store, token, "queue-backlog", cap: 1, ["mail", "sms"], cooldown: minute);
            var opener = await NotificationSeed.WriteAsync(app.Store, token, capped[0].Id, NotificationDeliveryState.Sent, 1);
            app.Clock.Advance(minute);
            var digest = (await app.Store.CreateNotificationDigestsAsync(token, Ct))!.Single();
            digest = await NotificationSeed.WriteAsync(app.Store, token, digest.Id, NotificationDeliveryState.Sent, 1);
            var retrying = await RuleFirings.FireAsync(app.Store, token, "job-4", _rule);
            retrying = await NotificationSeed.WriteAsync(
                app.Store, token, retrying.Id, NotificationDeliveryState.Pending, 2, "The channel did not answer within 10 s.", TimeSpan.FromMinutes(2));
            return new[] { pending, failed, opener, capped[1], digest, retrying };
        });

        var notifications = await app.NotificationsAsync();

        var deliveries = notifications.GetProperty("deliveries").EnumerateArray().ToList();
        deliveries.Select(d => d.GetProperty("id").GetInt64()).Should().Equal(seeded.Reverse().Select(d => d.Id), "newest first, by id");
        var start = NotificationApp.Start;
        ShouldBe(deliveries[5], seeded[0], "pending", attempts: 0, nextAttemptAt: start, lastError: null);
        ShouldBe(deliveries[4], seeded[1], "failed", attempts: 5, nextAttemptAt: null, lastError: "The channel answered 503.");
        ShouldBe(deliveries[3], seeded[2], "sent", attempts: 1, nextAttemptAt: null, lastError: null);
        ShouldBe(deliveries[2], seeded[3], "suppressed", attempts: 0, nextAttemptAt: null, lastError: null);
        ShouldBe(deliveries[1], seeded[4], "sent", attempts: 1, nextAttemptAt: null, lastError: null);
        ShouldBe(deliveries[0], seeded[5], "pending", attempts: 2, nextAttemptAt: start + TimeSpan.FromMinutes(5), lastError: "The channel did not answer within 10 s.");
        deliveries.Select(d => d.GetProperty("isDigest").GetBoolean()).Should().Equal([false, true, false, false, false, false]);
        deliveries[4].GetProperty("createdAt").GetDateTimeOffset().Should().Be(start + minute);
        deliveries[4].GetProperty("updatedAt").GetDateTimeOffset().Should().Be(start + (2 * minute), "the failure was written a minute later");
        var failed = notifications.GetProperty("failed").EnumerateArray().Should().ContainSingle().Subject;
        failed.GetRawText().Should().Be(deliveries[4].GetRawText(), "a failed delivery is written the same in both lists");
    }

    [Fact]
    [Trait("Req", "REQ-415")]
    public async Task AFailedDelivery_StaysListedInFailed_AfterMoreThan50NewerDeliveriesPushedItOutOfDeliveries()
    {
        await using var app = await NotificationApp.StartAsync();
        var (failedId, newer) = await NotificationSeed.AsHolderAsync(app.Store, async token =>
        {
            var failed = await RuleFirings.FireAsync(app.Store, token, "job-1", _rule);
            await NotificationSeed.WriteAsync(app.Store, token, failed.Id, NotificationDeliveryState.Failed, 5, "The channel answered 500.");
            var ids = new List<long>();
            for (var i = 0; i < DashboardNotifications.MaxListedDeliveries + 5; i++)
            {
                ids.Add((await RuleFirings.FireAsync(app.Store, token, $"job-{i + 2}", _rule)).Id);
            }

            return (failed.Id, ids);
        });

        var notifications = await app.NotificationsAsync();

        notifications.GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("id").GetInt64())
            .Should().Equal(Enumerable.Reverse(newer).Take(DashboardNotifications.MaxListedDeliveries), "the 50 newest, newest first");
        var failed = notifications.GetProperty("failed").EnumerateArray().Should().ContainSingle().Subject;
        failed.GetProperty("id").GetInt64().Should().Be(failedId);
        failed.GetProperty("lastError").GetString().Should().Be("The channel answered 500.");
    }

    public static TheoryData<int> FailedCounts => [0, 1, 49, 50, 51];

    [Theory]
    [MemberData(nameof(FailedCounts))]
    [Trait("Req", "REQ-415")]
    public async Task EachList_HoldsAtMostThe50Newest_NewestFirst(int count)
    {
        await using var app = await NotificationApp.StartAsync();
        var ids = await NotificationSeed.AsHolderAsync(app.Store, async token =>
        {
            var created = new List<long>();
            for (var i = 0; i < count; i++)
            {
                var delivery = await RuleFirings.FireAsync(app.Store, token, $"job-{i}", _rule);
                await NotificationSeed.WriteAsync(app.Store, token, delivery.Id, NotificationDeliveryState.Failed, 1, "The channel answered 400.");
                created.Add(delivery.Id);
            }

            return created;
        });

        var notifications = await app.NotificationsAsync();

        var expected = Enumerable.Reverse(ids).Take(DashboardNotifications.MaxListedDeliveries).ToList();
        foreach (var list in new[] { "deliveries", "failed" })
        {
            notifications.GetProperty(list).ValueKind.Should().Be(JsonValueKind.Array, list);
            notifications.GetProperty(list).EnumerateArray().Select(d => d.GetProperty("id").GetInt64()).Should().Equal(expected, "{0} of {1}", list, count);
        }
    }

    [Fact]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-92")]
    public async Task ADeliveryInAStateANewerNodeWrote_IsListedAsUnknownWithoutADueTime_AndTheOthersStillShow()
    {
        await using var app = await NotificationApp.StartAsync();
        var seeded = await NotificationSeed.AsHolderAsync(app.Store, async token => new[]
        {
            await RuleFirings.FireAsync(app.Store, token, "job-1", _rule),
            await RuleFirings.FireAsync(app.Store, token, "job-2", _rule),
            await RuleFirings.FireAsync(app.Store, token, "job-3", _rule),
        });
        app.Store.ChangeDeliveries = d => d.Id == seeded[1].Id ? d with { State = (NotificationDeliveryState)9 } : d;

        var notifications = await app.NotificationsAsync();

        var deliveries = notifications.GetProperty("deliveries").EnumerateArray().ToList();
        deliveries.Select(d => d.GetProperty("state").GetString()).Should().Equal(["pending", DashboardNotifications.Unknown, "pending"]);
        deliveries[1].GetProperty("nextAttemptAt").ValueKind.Should().Be(JsonValueKind.Null, "only a pending delivery is due");
        deliveries[1].GetProperty("subject").GetString().Should().Be("job-2");
        Enum.GetValues<NotificationDeliveryState>().Select(DashboardNotifications.StateText)
            .Should().Equal(["pending", "sent", "suppressed", "failed"], "each state this release has has a name of its own");
    }

    [Fact]
    [Trait("Req", "REQ-415")]
    public async Task WhenTheStoreFailsToReadTheDeliveries_TheReadIs503_WithoutTheStoresError()
    {
        await using var app = await NotificationApp.StartAsync();
        app.Store.DeliveryReadFailure = new InvalidOperationException("The store at db-host-7 refused the connection.");

        using var response = await app.App.GetAsync(NotificationApp.Notifications);
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        text.Should().NotContain("db-host-7");
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    public async Task ATestToAWebhookTheAllowlistRefuses_IsFailedAndListed_NamingOnlyTheHost_AndNoAnswerHoldsTheUrlOrTheLeaseToken()
    {
        const string host = "hooks.example.test";
        var url = new Uri($"https://{host}/services/{SecretScan.CanaryPassword}?sig={SecretScan.CanaryHeaderValue}");
        await using var app = await NotificationApp.StartAsync(b => b.AddAlerts(a => a
            .AddRule(NotificationSeed.Rule(_rule, "ops-hook"))
            .AddChannel(new NotificationChannel { Name = "ops-hook", Type = NotificationChannelType.Webhook, Url = url })));
        await app.RunUntilAsync(async () => await app.Store.GetNotificationRulesAsync(Ct) is not null, "the alerts node published its rules");
        var lease = (await app.Store.GetNotificationLeaseAsync(Ct))!;

        using var requested = await app.PostTestAsync(NotificationApp.Body(_rule));
        var answers = new List<string> { await requested.Content.ReadAsStringAsync(Ct) };
        requested.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var id = JsonDocument.Parse(answers[0]).RootElement.GetProperty("delivery").GetProperty("id").GetInt64();
        // The error is logged after the Failed write lands, so the wait is for both.
        await app.RunUntilAsync(
            async () => (await app.ListedAsync(id))?.GetProperty("state").GetString() == "failed" && app.App.Logged("NotificationDeliveryFailed").Count > 0,
            "the refused test failed and its error was logged");
        using var listed = await app.App.GetAsync(NotificationApp.Notifications);
        answers.Add(await listed.Content.ReadAsStringAsync(Ct));

        using var document = JsonDocument.Parse(answers[1]);
        var failed = document.RootElement.GetProperty("failed").EnumerateArray().Should().ContainSingle().Subject;
        failed.GetProperty("id").GetInt64().Should().Be(id);
        failed.GetProperty("isTest").GetBoolean().Should().BeTrue();
        failed.GetProperty("attempts").GetInt32().Should().Be(1, "a refused destination fails at once, as retrying cannot succeed");
        failed.GetProperty("nextAttemptAt").ValueKind.Should().Be(JsonValueKind.Null);
        failed.GetProperty("lastError").GetString().Should().Contain(host, "the error names the host the rules refused");
        foreach (var answer in answers)
        {
            answer.Should().NotContain(SecretScan.CanaryPassword).And.NotContain(SecretScan.CanaryHeaderValue)
                .And.NotContain("/services/").And.NotContain("sig=", "an answer names at most the webhook's host");
            answer.Should().NotContain(lease.Token, "the token is the credential of the holder's writes");
            answer.Should().NotContainEquivalentOf("token");
        }

        var error = app.App.Logged("NotificationDeliveryFailed").Should().ContainSingle().Subject;
        error.Level.Should().Be(LogLevel.Error);
        error.Message.Should().Contain(_rule).And.Contain("ops-hook").And.Contain(host);
        app.App.Logs.Entries.Should().AllSatisfy(e =>
        {
            var texts = (e.State ?? new Dictionary<string, object?>()).Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).Append(e.Message);
            texts.Should().NotContain(t => t != null && SecretScan.Find(t).Count > 0, "no log entry holds the webhook's URL ({0})", e.EventId.Name);
        });
    }

    private static void ShouldBe(JsonElement listed, NotificationDelivery stored, string state, int attempts, DateTimeOffset? nextAttemptAt, string? lastError)
    {
        listed.EnumerateObject().Select(p => p.Name).Should().Equal(
            ["id", "rule", "subject", "state", "isTest", "isDigest", "attempts", "createdAt", "updatedAt", "nextAttemptAt", "lastError", "node"]);
        var because = $"delivery {stored.Id}";
        listed.GetProperty("id").GetInt64().Should().Be(stored.Id, because);
        listed.GetProperty("rule").GetString().Should().Be(stored.Rule, because);
        listed.GetProperty("subject").GetString().Should().Be(stored.Subject, because);
        listed.GetProperty("state").GetString().Should().Be(state, because);
        listed.GetProperty("isTest").GetBoolean().Should().Be(stored.IsTest, because);
        listed.GetProperty("isDigest").GetBoolean().Should().Be(stored.IsDigest, because);
        listed.GetProperty("attempts").GetInt32().Should().Be(attempts, because);
        listed.GetProperty("createdAt").GetDateTimeOffset().Should().Be(stored.CreatedAt, because);
        listed.GetProperty("updatedAt").GetDateTimeOffset().Should().Be(stored.UpdatedAt, because);
        if (nextAttemptAt is { } due)
        {
            var written = listed.GetProperty("nextAttemptAt").GetDateTimeOffset();
            (written, written.Offset).Should().Be((due, TimeSpan.Zero), because);
        }
        else
        {
            listed.GetProperty("nextAttemptAt").ValueKind.Should().Be(JsonValueKind.Null, "{0} is final, so it is not due", because);
        }

        if (lastError is null)
        {
            listed.GetProperty("lastError").ValueKind.Should().Be(JsonValueKind.Null, because);
        }
        else
        {
            listed.GetProperty("lastError").GetString().Should().Be(lastError, because);
        }

        listed.GetProperty("node").GetString().Should().Be(NotificationSeed.Node, because);
    }
}
