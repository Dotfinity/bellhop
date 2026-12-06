using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// <c>POST {path}/api/notifications/test</c> over HTTP: a pending test delivery for a published rule, the same one while
/// it is pending, requested by a node that needs neither the client, the worker nor the alerts registration and sent by
/// the node that holds the notification lease; refused, writing nothing, for a rule nobody published, a body it cannot
/// use, a caller without operate and a read-only dashboard; audited; and documented.
/// </summary>
public sealed class DashboardNotificationTestTests
{
    private const string _rule = "dead-letters";

    /// <summary>Recognisable in a name a request sends, so a test can show no answer quotes it.</summary>
    private const string _sent = "Qx7sent";

    private static readonly Principal _operator = OperateApi.Operator;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- The test delivery ----

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task SendTest_ForAPublishedRule_Is202_WithAPendingTestDelivery_RecordingTheNodeThatServedIt()
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule), NotificationSeed.Rule("other-rule"));

        var delivery = await app.RequestTestAsync(_rule);

        ShouldBePendingTest(delivery, app.NodeId);
        var stored = (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().ContainSingle().Subject;
        stored.Id.Should().Be(delivery.GetProperty("id").GetInt64());
        (stored.Rule, stored.Subject, stored.IsTest, stored.State).Should().Be((_rule, NotificationDelivery.TestSubject, true, NotificationDeliveryState.Pending));
        (await app.ListedAsync(stored.Id)).Should().NotBeNull("the new delivery is listed");
        ShouldBePendingTest((await app.ListedAsync(stored.Id))!.Value, app.NodeId);
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task SendTestAgain_WhileTheTestIsPending_AnswersTheSameDelivery_AndCreatesNoOther()
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule), NotificationSeed.Rule("other-rule"));
        var first = await app.RequestTestAsync(_rule);
        app.Clock.Advance(TimeSpan.FromMinutes(1));

        var second = await app.RequestTestAsync(_rule);
        var other = await app.RequestTestAsync("other-rule");

        second.GetRawText().Should().Be(first.GetRawText(), "the pending test is answered as it is stored, its times included");
        other.GetProperty("id").GetInt64().Should().NotBe(first.GetProperty("id").GetInt64(), "another rule has a test of its own");
        (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Select(d => d.Rule).Should().Equal(["other-rule", _rule]);
    }

    public static TheoryData<NotificationDeliveryState> FinalStates => [NotificationDeliveryState.Sent, NotificationDeliveryState.Failed];

    [Theory]
    [MemberData(nameof(FinalStates))]
    [Trait("Req", "REQ-409")]
    public async Task SendTest_AfterTheLastTestWasSentOrFailed_CreatesANewPendingTest(NotificationDeliveryState final)
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        var first = (await app.RequestTestAsync(_rule)).GetProperty("id").GetInt64();
        await NotificationSeed.AsHolderAsync(app.Store, token => NotificationSeed.WriteAsync(
            app.Store, token, first, final, attempts: 1, error: final == NotificationDeliveryState.Failed ? "The channel answered 410." : null));
        app.Clock.Advance(TimeSpan.FromMinutes(1));

        var next = await app.RequestTestAsync(_rule);

        next.GetProperty("id").GetInt64().Should().BeGreaterThan(first, "a test that is no longer pending is not answered again");
        ShouldBePendingTest(next, app.NodeId, NotificationApp.Start.AddMinutes(1));
        (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Select(d => (d.Id, d.State))
            .Should().Equal((next.GetProperty("id").GetInt64(), NotificationDeliveryState.Pending), (first, final));
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task SendTest_WhileARealDeliveryForTheRuleIsPendingOrSuppressed_CreatesTheTestPending_AndLeavesTheRealOnesAsTheyWere()
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        var real = await NotificationSeed.AsHolderAsync(app.Store, async token => new[]
        {
            await NotificationSeed.CreateAsync(app.Store, token, _rule, "job-41"),
            await NotificationSeed.CreateAsync(app.Store, token, _rule, "job-42", NotificationDeliveryState.Suppressed),
        });

        var test = await app.RequestTestAsync(_rule);

        ShouldBePendingTest(test, app.NodeId);
        test.GetProperty("id").GetInt64().Should().BeGreaterThan(real[1].Id);
        var stored = await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct);
        stored.Should().HaveCount(3);
        stored.Skip(1).Should().Equal(real.Reverse(), "the real deliveries are not changed");
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task SendTest_ForARuleWithTheLongestName_Is202()
    {
        var longest = new string('r', NotificationRule.MaxNameLength);
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(longest));

        var delivery = await app.RequestTestAsync(longest);

        delivery.GetProperty("rule").GetString().Should().Be(longest);
    }

    // ---- Who sends it ----

    public static TheoryData<bool> AlertsNodeFirst => [true, false];

    [Theory]
    [MemberData(nameof(AlertsNodeFirst))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-118")]
    public async Task ATestRequestedOnANodeWithoutTheAlertsClientOrWorker_IsSentByTheAlertsNode_ThroughTheRulesChannel(bool alertsNodeFirst)
    {
        await using var dashboard = await NotificationApp.StartAsync();
        NotificationApp? alerts = null;
        try
        {
            long id;
            if (alertsNodeFirst)
            {
                alerts = await StartAlertsNodeAsync(dashboard);
                await dashboard.RunUntilAsync(async () => await dashboard.Store.GetNotificationRulesAsync(Ct) is not null, "the alerts node published its rules");
                id = (await dashboard.RequestTestAsync(_rule)).GetProperty("id").GetInt64();
            }
            else
            {
                // Requested while no alerts node runs, from the rules the last holder published.
                await NotificationSeed.PublishAsync(dashboard.Store, NotificationSeed.Rule(_rule, "ops-log"));
                id = (await dashboard.RequestTestAsync(_rule)).GetProperty("id").GetInt64();
                alerts = await StartAlertsNodeAsync(dashboard);
            }

            await dashboard.RunUntilAsync(
                async () => (await dashboard.ListedAsync(id))?.GetProperty("state").GetString() == "sent", "the alerts node sent the test");

            var sent = (await dashboard.ListedAsync(id))!.Value;
            sent.GetProperty("isTest").GetBoolean().Should().BeTrue();
            sent.GetProperty("attempts").GetInt32().Should().Be(1);
            sent.GetProperty("nextAttemptAt").ValueKind.Should().Be(JsonValueKind.Null, "a sent delivery is not attempted again");
            sent.GetProperty("lastError").ValueKind.Should().Be(JsonValueKind.Null);
            sent.GetProperty("node").GetString().Should().Be(alerts.NodeId, "the holder wrote the outcome");
            var alert = alerts.App.Logged("NotificationAlert").Should().ContainSingle("the Logger channel wrote the test once").Subject;
            (alert.Level, alert.Value("DeliveryId"), alert.Value("Rule"), alert.Value("Subject"))
                .Should().Be((LogLevel.Critical, (object?)id, (object?)_rule, (object?)NotificationDelivery.TestSubject));
            dashboard.App.Logs.Entries.Where(e => e.EventId.Id is >= 1035 and <= 1074)
                .Should().BeEmpty("the dashboard node evaluates and sends nothing");
            dashboard.App.Logged("DashboardActionPerformed").Should().ContainSingle();
        }
        finally
        {
            if (alerts is not null)
            {
                await alerts.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    public async Task ATestRequestedWhileNoAlertsNodeRuns_StaysPendingWithNoAttempt_AndIsListedAsPending()
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        var id = (await app.RequestTestAsync(_rule)).GetProperty("id").GetInt64();

        for (var i = 0; i < 60; i++)
        {
            app.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(2, Ct);
        }

        var listed = await app.ListedAsync(id);
        listed.Should().NotBeNull("the test is listed");
        ShouldBePendingTest(listed!.Value, app.NodeId);
        (await app.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull("no node took the lease, so none sends");
        (await app.NotificationsAsync()).GetProperty("failed").GetArrayLength().Should().Be(0);
    }

    // ---- Refusals ----

    public static TheoryData<string> UnknownRules => ["nothing published", "an empty set published", "another name", "another case", "a rule no longer published"];

    [Theory]
    [MemberData(nameof(UnknownRules))]
    [Trait("Req", "REQ-409")]
    public async Task SendTest_ForARuleNoHolderPublished_Is404WithoutQuotingTheName_AndCreatesNothing(string unknown)
    {
        await using var app = await NotificationApp.StartAsync();
        var name = $"{_sent}-rule";
        switch (unknown)
        {
            case "nothing published":
                break;
            case "an empty set published":
                await NotificationSeed.PublishAsync(app.Store);
                break;
            case "another name":
                await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
                break;
            case "another case":
                await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(name.ToUpperInvariant()));
                break;
            default:
                await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(name));
                await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
                break;
        }

        using var response = await app.PostTestAsync(NotificationApp.Body(name));
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, unknown);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        Detail(text).Should().Be(DashboardNotifications.UnknownRule);
        text.Should().NotContainEquivalentOf(_sent, "the answer never quotes the name sent ({0})", unknown);
        (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().BeEmpty(unknown);
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("UnknownRule");
    }

    public static TheoryData<string, string> RefusedBodies => new()
    {
        { "no rule", "{}" },
        { "a null rule", "{\"rule\":null}" },
        { "an empty rule", "{\"rule\":\"\"}" },
        { "a blank rule", "{\"rule\":\"   \"}" },
        { "a rule with white space around it", $"{{\"rule\":\" {_sent} \"}}" },
        { "a rule with a control character", $"{{\"rule\":\"{_sent}\\u0007\"}}" },
        { "a rule with a line break", $"{{\"rule\":\"{_sent}\\nmore\"}}" },
        { "a rule one character too long", $"{{\"rule\":\"{_sent}{new string('r', NotificationRule.MaxNameLength + 1 - _sent.Length)}\"}}" },
        { "a rule that is a number", "{\"rule\":42}" },
        { "a rule that is an array", $"{{\"rule\":[\"{_sent}\"]}}" },
        { "another property", $"{{\"rule\":\"{_rule}\",\"name\":\"{_sent}\"}}" },
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-301")]
    public async Task SendTest_WithABodyItCannotUse_Is400NamingWhatIsWrong_WithoutQuotingIt_AndNeverReachesTheStore(string refused, string body)
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule), NotificationSeed.Rule(_sent));

        using var response = await app.PostTestAsync(body);
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused);
        var detail = Detail(text);
        detail.Should().ContainAny(["rule", "name"], refused);
        detail.Should().NotContain(_sent, "the answer never quotes what was sent ({0})", refused);
        detail.Should().NotMatchRegex(@"[\u0000-\u001f]", refused);
        app.Store.TestRequests.Should().Be(0, "a body that cannot be used never reaches the store ({0})", refused);
        (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().BeEmpty(refused);
    }

    public static TheoryData<string> GuardedRequests => ["from another site", "as text/plain", "without a content type", "with a body over 16 KiB"];

    [Theory]
    [MemberData(nameof(GuardedRequests))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-301")]
    public async Task SendTest_RefusedByTheOperateGuard_NeverReachesTheStore_AndCreatesNoDelivery(string guarded)
    {
        await using var app = await NotificationApp.StartAsync(environment: "Production", protect: Policies);
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        var body = NotificationApp.Body(_rule);
        using var request = new HttpRequestMessage(HttpMethod.Post, NotificationApp.Test);
        _operator.Apply(request);
        HttpStatusCode expected;
        switch (guarded)
        {
            case "from another site":
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
                expected = HttpStatusCode.Forbidden;
                break;
            case "as text/plain":
                request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
                expected = HttpStatusCode.UnsupportedMediaType;
                break;
            case "without a content type":
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                expected = HttpStatusCode.UnsupportedMediaType;
                break;
            default:
                request.Content = new StringContent(body + new string(' ', (16 * 1024) + 1 - Encoding.UTF8.GetByteCount(body)), Encoding.UTF8, "application/json");
                expected = HttpStatusCode.RequestEntityTooLarge;
                break;
        }

        using var response = await app.App.Client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(expected, guarded);
        app.Store.TestRequests.Should().Be(0, guarded);
        (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().BeEmpty(guarded);
        (await app.RequestTestAsync(_rule, _operator)).GetProperty("state").GetString()
            .Should().Be("pending", "the same body is served without the guard's reason ({0})", guarded);
    }

    public static TheoryData<string> ReadOnlySetups => ["open in Development", "separate policies"];

    [Theory]
    [MemberData(nameof(ReadOnlySetups))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-302")]
    public async Task OnAReadOnlyDashboard_SendTestIsRefusedAsEveryOperateAction_AndNothingIsWritten(string setup)
    {
        var development = setup == "open in Development";
        await using var app = await NotificationApp.StartAsync(
            environment: development ? "Development" : "Production",
            protect: development ? d => d.ReadOnly() : d => Policies(d).ReadOnly());
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));

        using var response = await app.PostTestAsync(NotificationApp.Body(_rule), development ? null : _operator);
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Detail(text).Should().Contain("read-only");
        app.Store.TestRequests.Should().Be(0, "a read-only dashboard never asks the store");
        (await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().BeEmpty();
        (await app.App.GetAsync(NotificationApp.Notifications, development ? null : OperateApi.Viewer)).StatusCode.Should().Be(HttpStatusCode.OK, "the reads are served");
    }

    public static TheoryData<string, string, HttpStatusCode> Callers => new()
    {
        { "open in Development", "anonymous", HttpStatusCode.Accepted },
        { "separate policies", "operator", HttpStatusCode.Accepted },
        { "separate policies", "viewer", HttpStatusCode.Forbidden },
        { "separate policies", "signed in without a permission", HttpStatusCode.Forbidden },
        { "separate policies", "anonymous", HttpStatusCode.Unauthorized },
        { "anonymous viewers", "anonymous", HttpStatusCode.Forbidden },
        { "roles", "Admins", HttpStatusCode.Accepted },
        { "roles", "Support", HttpStatusCode.Forbidden },
    };

    [Theory]
    [MemberData(nameof(Callers))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "REQ-306")]
    public async Task SendTest_IsServedOnlyToACallerWithOperate_AndARefusedCallerWritesNothing(string setup, string caller, HttpStatusCode expected)
    {
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder> protect = setup switch
        {
            "open in Development" => d => d,
            "separate policies" => Policies,
            "anonymous viewers" => d => d.AllowAnonymous(),
            _ => d => d.RequireRole(DashboardPermission.View, "Support").RequireRole(DashboardPermission.Operate, "Admins"),
        };
        var principal = caller switch
        {
            "anonymous" => Principal.Anonymous,
            "operator" => _operator,
            "viewer" => OperateApi.Viewer,
            "signed in without a permission" => new Principal("nobody"),
            _ => new Principal("ana") { Roles = [caller] },
        };
        await using var app = await NotificationApp.StartAsync(environment: setup == "open in Development" ? "Development" : "Production", protect: protect);
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));

        using var response = await app.PostTestAsync(NotificationApp.Body(_rule), principal);

        response.StatusCode.Should().Be(expected, $"{setup}: {caller}");
        var stored = await app.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct);
        if (expected == HttpStatusCode.Accepted)
        {
            stored.Should().ContainSingle().Which.IsTest.Should().BeTrue();
        }
        else
        {
            stored.Should().BeEmpty("a refused caller writes nothing ({0}: {1})", setup, caller);
            app.Store.TestRequests.Should().Be(0);
        }
    }

    // ---- The audit log and the store's failures ----

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-301")]
    public async Task EverySendTest_IsAuditedWithItsPrincipalActionTargetAndResult_AndARefusalWithItsReason()
    {
        await using var app = await NotificationApp.StartAsync(environment: "Production", protect: Policies);
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));

        await app.RequestTestAsync(_rule, _operator);
        await app.RequestTestAsync(_rule, _operator);
        (await app.PostTestAsync(NotificationApp.Body("not-published"), _operator)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var audited = $"\"{_operator.Name}\"";
        var done = app.App.Logged("DashboardActionPerformed");
        done.Select(e => (e.EventId.Id, e.Level, e.Value("Principal"), e.Value("Action"), e.Value("Target"), e.Value("Result"))).Should().Equal(
            (3012, LogLevel.Information, (object?)audited, (object?)"send notification test", (object?)$"notification rule \"{_rule}\"", (object?)"test delivery 1 is pending"),
            (3012, LogLevel.Information, audited, "send notification test", $"notification rule \"{_rule}\"", "test delivery 1 is pending"));
        app.App.Logged("DashboardActionRejected").Select(e => (e.EventId.Id, e.Value("Principal"), e.Value("Action"), e.Value("Target"), e.Value("Rejection")))
            .Should().Equal((3013, (object?)audited, (object?)"send notification test", (object?)"notification rule \"not-published\"", (object?)"UnknownRule"));
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task WhenTheStoreFailsTheTestRequest_ItIs503WithTheFixedText_AndTheErrorGoesOnlyToTheLog()
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        var failure = new InvalidOperationException("The store at db-host-7 refused the connection.");
        app.Store.TestRequestFailure = failure;

        using var response = await app.PostTestAsync(NotificationApp.Body(_rule));
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        Detail(text).Should().Be(DashboardActions.Failed);
        text.Should().NotContain("db-host-7");
        var failed = app.App.Logged("DashboardActionFailed").Should().ContainSingle().Subject;
        (failed.EventId.Id, failed.Level, failed.Exception, failed.Value("Action")).Should().Be((3014, LogLevel.Warning, (Exception?)failure, (object?)"send notification test"));
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();

        app.Store.TestRequestFailure = null;
        (await app.RequestTestAsync(_rule)).GetProperty("id").GetInt64().Should().Be(1, "the failed request wrote nothing, and the next one is served");
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task AStoreThatCannotKeepATestDelivery_Is409NothingWasChanged()
    {
        await using var app = await NotificationApp.StartAsync();
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        app.Store.TestRequestFailure = new NotSupportedException("This store keeps no notification delivery.");

        using var response = await app.PostTestAsync(NotificationApp.Body(_rule));
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Detail(text).Should().Be(DashboardActions.NotSupported);
        app.App.Logged("DashboardActionRejected").Should().ContainSingle().Which.Value("Rejection").Should().Be("NotSupported");
    }

    // ---- The OpenAPI document ----

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-92")]
    public async Task EachStatusSendTestAnswers_IsDocumentedForIt_AndEachRefusalIsAProblem()
    {
        await using var app = await NotificationApp.StartAsync(environment: "Production", protect: Policies);
        await NotificationSeed.PublishAsync(app.Store, NotificationSeed.Rule(_rule));
        var document = await Json.ReadAsync(await app.App.GetAsync(TestApp.Path + "/api/openapi.json", OperateApi.Viewer));
        var operation = document.GetProperty("paths").GetProperty("/notifications/test").GetProperty("post");
        var responses = operation.GetProperty("responses");
        var answered = new List<HttpStatusCode>();

        await ShouldBeDocumentedAsync(NotificationApp.Body(_rule), _operator, HttpStatusCode.Accepted);
        await ShouldBeDocumentedAsync("{}", _operator, HttpStatusCode.BadRequest);
        await ShouldBeDocumentedAsync(NotificationApp.Body(_rule), Principal.Anonymous, HttpStatusCode.Unauthorized);
        await ShouldBeDocumentedAsync(NotificationApp.Body(_rule), OperateApi.Viewer, HttpStatusCode.Forbidden);
        await ShouldBeDocumentedAsync(NotificationApp.Body("not-published"), _operator, HttpStatusCode.NotFound);
        app.Store.TestRequestFailure = new NotSupportedException();
        await ShouldBeDocumentedAsync(NotificationApp.Body(_rule), _operator, HttpStatusCode.Conflict);
        app.Store.TestRequestFailure = new InvalidOperationException("The store is down.");
        await ShouldBeDocumentedAsync(NotificationApp.Body(_rule), _operator, HttpStatusCode.ServiceUnavailable);

        responses.EnumerateObject().Select(r => r.Name).Should().Contain(answered.Select(s => ((int)s).ToString(CultureInfo.InvariantCulture)));
        operation.GetProperty("operationId").GetString().Should().Be("sendNotificationTest");

        async Task ShouldBeDocumentedAsync(string body, Principal principal, HttpStatusCode status)
        {
            using var response = await app.PostTestAsync(body, principal);
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(status, text);
            answered.Add(status);
            responses.TryGetProperty(((int)status).ToString(CultureInfo.InvariantCulture), out _).Should().BeTrue("the {0} it answers is documented", (int)status);
            if (status is HttpStatusCode.Accepted or HttpStatusCode.Unauthorized)
            {
                return;
            }

            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json", status.ToString());
        }
    }

    private static BellhopDashboardConventionBuilder Policies(BellhopDashboardConventionBuilder dashboard) =>
        dashboard.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy);

    private static Task<NotificationApp> StartAlertsNodeAsync(NotificationApp dashboard) => NotificationApp.StartAsync(
        b => b.AddAlerts(a => a
            .AddRule(NotificationSeed.Rule(_rule, "ops-log"))
            .AddChannel(new NotificationChannel { Name = "ops-log", Type = NotificationChannelType.Logger })),
        mapped: false,
        shared: dashboard);

    private static void ShouldBePendingTest(JsonElement delivery, string node, DateTimeOffset? at = null)
    {
        var created = at ?? NotificationApp.Start;
        delivery.EnumerateObject().Select(p => p.Name).Should().Equal(
            ["id", "rule", "subject", "state", "isTest", "isDigest", "attempts", "createdAt", "updatedAt", "nextAttemptAt", "lastError", "node"],
            "every property is written, in the documented order");
        delivery.GetProperty("id").GetInt64().Should().BePositive();
        delivery.GetProperty("rule").GetString().Should().Be(_rule);
        delivery.GetProperty("subject").GetString().Should().Be(NotificationDelivery.TestSubject);
        delivery.GetProperty("state").GetString().Should().Be("pending");
        delivery.GetProperty("isTest").GetBoolean().Should().BeTrue();
        delivery.GetProperty("isDigest").GetBoolean().Should().BeFalse();
        delivery.GetProperty("attempts").GetInt32().Should().Be(0);
        foreach (var time in new[] { "createdAt", "updatedAt", "nextAttemptAt" })
        {
            var value = delivery.GetProperty(time).GetDateTimeOffset();
            (value, value.Offset).Should().Be((created, TimeSpan.Zero), "{0} is the store's time of the request, in UTC", time);
        }

        delivery.GetProperty("lastError").ValueKind.Should().Be(JsonValueKind.Null);
        delivery.GetProperty("node").GetString().Should().Be(node, "no node attempted it yet, so it records the node whose dashboard requested it");
    }

    private static string Detail(string problem)
    {
        using var document = JsonDocument.Parse(problem);
        return document.RootElement.GetProperty("detail").GetString()!;
    }
}
