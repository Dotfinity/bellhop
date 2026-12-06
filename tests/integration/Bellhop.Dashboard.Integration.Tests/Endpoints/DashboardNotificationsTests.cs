using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// <c>GET {path}/api/notifications</c> over HTTP: the rules a node with the alerts registration loads from configuration
/// and code, as its lease publishes them to the store, the lease's holder without its token, and who may read them.
/// </summary>
public sealed class DashboardNotificationsTests
{
    private const string _notifications = TestApp.Path + "/api/notifications";
    private const string _rules = "Bellhop:Notifications:Rules:";

    private static readonly Principal _viewer = new("vic", "view");

    private static readonly NotificationRule _deadLetters = new()
    {
        Name = "dead-letters",
        Trigger = NotificationTrigger.DeadLettered,
        Channel = "ops-mail",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task ARuleOnlyInConfigurationAndAnotherOnlyInCode_AreBothListed_WithTheirSettings()
    {
        await using var app = await StartAsync(
            b => b.AddAlerts(a => a.AddRule(new NotificationRule
            {
                Name = "queue-backlog",
                Trigger = NotificationTrigger.QueueDepth,
                Channel = "ops-chat",
                Threshold = 1000,
                Template = "{subject} holds {value} jobs",
            })),
            new Dictionary<string, string?>
            {
                [_rules + "failing-imports:Trigger"] = "FailureRate",
                [_rules + "failing-imports:Channel"] = "ops-mail",
                [_rules + "failing-imports:Threshold"] = "0.25",
                [_rules + "failing-imports:Window"] = "00:05:00",
                [_rules + "failing-imports:Cooldown"] = "1.06:00:00",
            });

        var notifications = await PublishedAsync(app);

        var rules = Listed(notifications);
        rules.Select(r => r.GetProperty("name").GetString()).Should().Equal(["failing-imports", "queue-backlog"], "the store's order, by name");
        ShouldBe(rules[0], new Dictionary<string, object?>
        {
            ["name"] = "failing-imports",
            ["trigger"] = "failureRate",
            ["channel"] = "ops-mail",
            ["threshold"] = 0.25,
            ["window"] = "00:05:00",
            ["tolerance"] = null,
            ["template"] = null,
            ["cooldown"] = "1.06:00:00",
            ["origin"] = "configuration",
            ["overridesConfiguration"] = false,
        });
        ShouldBe(rules[1], new Dictionary<string, object?>
        {
            ["name"] = "queue-backlog",
            ["trigger"] = "queueDepth",
            ["channel"] = "ops-chat",
            ["threshold"] = 1000.0,
            ["window"] = null,
            ["tolerance"] = null,
            ["template"] = "{subject} holds {value} jobs",
            ["cooldown"] = "00:10:00",
            ["origin"] = "code",
            ["overridesConfiguration"] = false,
        });
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task ARuleInConfigurationAndInCode_IsListedOnce_WithTheCodesSettings_AsReplacingTheConfigurations()
    {
        await using var app = await StartAsync(
            b => b.AddAlerts(a => a.AddRule(new NotificationRule
            {
                Name = "dead-letters",
                Trigger = NotificationTrigger.RecurringLate,
                Channel = "pager",
                Tolerance = TimeSpan.FromMinutes(2),
                Cooldown = TimeSpan.FromMinutes(5),
            })),
            new Dictionary<string, string?>
            {
                // Another case of the same name: rule names ignore case, as configuration keys do.
                [_rules + "Dead-Letters:Trigger"] = "DeadLettered",
                [_rules + "Dead-Letters:Channel"] = "ops-mail",
                [_rules + "Dead-Letters:Template"] = "from configuration",
                [_rules + "Dead-Letters:Cooldown"] = "01:00:00",
            });

        var notifications = await PublishedAsync(app);

        var rule = Listed(notifications).Should().ContainSingle().Subject;
        ShouldBe(rule, new Dictionary<string, object?>
        {
            ["name"] = "dead-letters",
            ["trigger"] = "recurringLate",
            ["channel"] = "pager",
            ["threshold"] = null,
            ["window"] = null,
            ["tolerance"] = "00:02:00",
            ["template"] = null,
            ["cooldown"] = "00:05:00",
            ["origin"] = "code",
            ["overridesConfiguration"] = true,
        });
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task WithRulesConfiguredButNoAlertsRegistration_NoNodeHoldsTheLease_AndNoRuleIsPublished()
    {
        await using var app = await StartAsync(
            b => b.AddClient(),
            new Dictionary<string, string?>
            {
                [_rules + "dead-letters:Trigger"] = "DeadLettered",
                [_rules + "dead-letters:Channel"] = "ops-mail",
            });

        var notifications = await Json.ReadAsync(await app.GetAsync(_notifications));

        notifications.GetProperty("lease").ValueKind.Should().Be(JsonValueKind.Null);
        notifications.GetProperty("published").ValueKind.Should().Be(JsonValueKind.Null);
        notifications.EnumerateObject().Select(p => p.Name).Should().Equal(["lease", "published", "deliveries", "failed"]);
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task TheLeasesHolder_IsListedWithItsExpiry_AndTheLeasesTokenIsNeverSent()
    {
        await using var app = await StartAsync(b => b.AddAlerts(a => a.AddRule(_deadLetters)));
        var notifications = await PublishedAsync(app);
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var lease = await store.GetNotificationLeaseAsync(Ct);
        lease.Should().NotBeNull("the alerts node holds the lease it published under");

        using var response = await app.GetAsync(_notifications);
        var body = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var listed = document.RootElement.GetProperty("lease");
        listed.EnumerateObject().Select(p => p.Name).Should().Equal(["node", "expiresAt"]);
        listed.GetProperty("node").GetString().Should().Be(lease!.Node);
        listed.GetProperty("expiresAt").GetDateTimeOffset().Should().BeOnOrAfter(lease.ExpiresAt, "a renewal can only move it on");
        notifications.GetProperty("published").GetProperty("node").GetString().Should().Be(lease.Node, "the holder published the rules");
        notifications.GetProperty("published").GetProperty("at").GetDateTimeOffset().Should().BeOnOrBefore(lease.ExpiresAt);
        body.Should().NotContain(lease.Token, "the token is the credential of the holder's writes");
        body.Should().NotContainEquivalentOf("token");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task WhileTheNodeIsNotRunning_TheReadIs503()
    {
        await using var app = await StartAsync(b => b.AddAlerts(a => a.AddRule(_deadLetters)));
        await PublishedAsync(app);
        app.App.Services.GetRequiredService<NodeStore>().StartFailed();

        using var response = await app.GetAsync(_notifications);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("The Bellhop node is not running.").And.NotContain("dead-letters");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-92")]
    public async Task ARuleWithATriggerAndOriginANewerNodePublished_IsListedAsUnknown_AndTheOtherRulesStillShow()
    {
        var store = new PublishedRulesStore(new InMemoryJobStore(TimeProvider.System));
        await using var app = await StartAsync(b => b.UseStore(store));
        var at = new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);
        var future = new NotificationRule { Name = "from-a-newer-node", Trigger = (NotificationTrigger)99, Channel = "pager" };
        store.Rules = new NotificationRuleSet(
            "alerts-9",
            at,
            [
                new PublishedNotificationRule(_deadLetters, NotificationRuleOrigin.Code, OverridesConfiguration: false),
                new PublishedNotificationRule(future, (NotificationRuleOrigin)7, OverridesConfiguration: false),
            ]);

        var notifications = await Json.ReadAsync(await app.GetAsync(_notifications));

        var rules = Listed(notifications);
        rules.Select(r => r.GetProperty("name").GetString()).Should().Equal(["dead-letters", "from-a-newer-node"]);
        rules[0].GetProperty("trigger").GetString().Should().Be("deadLettered");
        rules[1].GetProperty("trigger").GetString().Should().Be(DashboardNotifications.Unknown);
        rules[1].GetProperty("origin").GetString().Should().Be(DashboardNotifications.Unknown);
        rules[1].GetProperty("channel").GetString().Should().Be("pager");
        notifications.GetProperty("published").GetProperty("node").GetString().Should().Be("alerts-9");
    }

    public static TheoryData<string, HttpStatusCode> PolicyCallers => new()
    {
        { "anonymous", HttpStatusCode.Unauthorized },
        { "signed in without a permission", HttpStatusCode.Forbidden },
        { "with view", HttpStatusCode.OK },
        { "with operate", HttpStatusCode.OK },
    };

    [Theory]
    [MemberData(nameof(PolicyCallers))]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-300")]
    public async Task UnderSeparatePolicies_TheRulesAreServedOnlyWithViewOrOperate(string caller, HttpStatusCode expected)
    {
        var principal = caller switch
        {
            "anonymous" => Principal.Anonymous,
            "signed in without a permission" => new Principal("nobody"),
            "with view" => _viewer,
            _ => new Principal("olga", "operate"),
        };
        await using var app = await StartAsync(
            b => b.AddAlerts(a => a.AddRule(_deadLetters)),
            environment: "Production",
            protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy));
        await PublishedAsync(app, _viewer);

        await ShouldBeServedAsync(app, principal, expected);
    }

    public static TheoryData<string, HttpStatusCode> RoleCallers => new()
    {
        { "anonymous", HttpStatusCode.Unauthorized },
        { "Other", HttpStatusCode.Forbidden },
        { "Support", HttpStatusCode.OK },
        { "Admins", HttpStatusCode.OK },
    };

    [Theory]
    [MemberData(nameof(RoleCallers))]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "REQ-306")]
    public async Task UnderRoleGrants_TheRulesAreServedOnlyToARoleGrantedViewOrOperate(string role, HttpStatusCode expected)
    {
        var principal = role == "anonymous" ? Principal.Anonymous : new Principal("ana") { Roles = [role] };
        await using var app = await StartAsync(
            b => b.AddAlerts(a => a.AddRule(_deadLetters)),
            environment: "Production",
            protect: d => d.RequireRole(DashboardPermission.View, "Support").RequireRole(DashboardPermission.Operate, "Admins"));
        await PublishedAsync(app, new Principal("sam") { Roles = ["Support"] });

        await ShouldBeServedAsync(app, principal, expected);
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-92")]
    public void EachTrigger_IsWrittenInCamelCase_AndNoTwoShareAName()
    {
        var triggers = Enum.GetValues<NotificationTrigger>();

        foreach (var trigger in triggers)
        {
            DashboardNotifications.TriggerText(trigger).Should().Be(char.ToLowerInvariant(trigger.ToString()[0]) + trigger.ToString()[1..]);
        }

        triggers.Select(DashboardNotifications.TriggerText).Should().OnlyHaveUniqueItems();
        Enum.GetValues<NotificationRuleOrigin>().Select(DashboardNotifications.OriginText).Should().Equal(["code", "configuration"]);
    }

    private static async Task<TestApp> StartAsync(
        Action<BellhopBuilder> bellhop,
        IReadOnlyDictionary<string, string?>? configuration = null,
        string environment = "Development",
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder>? protect = null)
    {
        var app = TestApp.Create(
            environment,
            a => (protect ?? (d => d))(a.MapBellhopDashboard(TestApp.Path)),
            bellhop,
            recordingStore: false,
            configuration: configuration);
        await app.StartAsync();
        return app;
    }

    /// <summary>
    /// Reads the endpoint until the alerts node, whose first pass runs once the node is marked running, has published
    /// its rules.
    /// </summary>
    private static async Task<JsonElement> PublishedAsync(TestApp app, Principal? principal = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var notifications = await Json.ReadAsync(await app.GetAsync(_notifications, principal));
            if (notifications.GetProperty("published").ValueKind != JsonValueKind.Null
                && notifications.GetProperty("lease").ValueKind != JsonValueKind.Null)
            {
                return notifications;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting until the alerts node published its rules.");
            }

            await Task.Delay(5, Ct);
        }
    }

    private static List<JsonElement> Listed(JsonElement notifications) =>
        [.. notifications.GetProperty("published").GetProperty("rules").EnumerateArray()];

    private static void ShouldBe(JsonElement rule, IReadOnlyDictionary<string, object?> expected)
    {
        rule.EnumerateObject().Select(p => p.Name).Should().Equal(expected.Keys, "every property is written, in the documented order");
        foreach (var (name, value) in expected)
        {
            var actual = rule.GetProperty(name);
            switch (value)
            {
                case null:
                    actual.ValueKind.Should().Be(JsonValueKind.Null, name);
                    break;
                case string text:
                    actual.GetString().Should().Be(text, name);
                    break;
                case bool flag:
                    actual.GetBoolean().Should().Be(flag, name);
                    break;
                case double number:
                    actual.GetDouble().Should().Be(number, name);
                    break;
                default:
                    throw new ArgumentException($"No comparison for {value.GetType()}.", nameof(expected));
            }
        }
    }

    private static async Task ShouldBeServedAsync(TestApp app, Principal principal, HttpStatusCode expected)
    {
        using var response = await app.GetAsync(_notifications, principal);
        var body = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(expected, principal.ToString());
        if (expected == HttpStatusCode.OK)
        {
            body.Should().Contain("dead-letters");
        }
        else
        {
            body.Should().NotContain("dead-letters", "a refused request is not shown the rules").And.NotContain("ops-mail");
        }
    }
}
