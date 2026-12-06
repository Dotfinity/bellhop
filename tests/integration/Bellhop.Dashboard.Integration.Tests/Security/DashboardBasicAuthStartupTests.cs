using System.Collections.Concurrent;
using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Dashboard.Tests.Hosting;
using Bellhop.Hosting;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// RequireBasicAuth() at the node's start: the users are read from configuration, then the code's action, and checked
/// with the checks that need no store, so a password that is not a supported salted hash stops the start before the
/// store is contacted, with a message that names the user and quotes nothing of what was configured. Basic
/// authentication is the dashboard's authorization requirement, so neither the open Development grant nor the
/// production refusal applies, and it cannot be combined with the host's.
/// </summary>
public sealed class DashboardBasicAuthStartupTests
{
    private const string _section = "Bellhop:Dashboard:BasicAuth";

    // Configured as the second user's PasswordHash; each must stop the start. None of them is any test user's hash.
    private const string _plainText = "plain-pw-6a0e93f1d2";
    private const string _argon2 = "$argon2id$v=19$m=65536,t=3,p=4$YXJnb25zYWx0YXJnb25zYWx0$9Qk1pXc3wT7lBvRZy2mH0aE5uN8sDfGjKqLoPiUtYrW";
    private const string _sha1 = "$pbkdf2-sha1$i=600000$c2hhMXNhbHRzaGExc2FsdA$q83vEclyCfmh1WnUrAn1+Q7jzOcVhPcK";

    public static TheoryData<string> OtherEnvironments => ["Production", "Staging", "Custom"];

    public static TheoryData<string, string> UnsupportedPasswords => new()
    {
        { _plainText, "plain text" },
        { _argon2, "Argon2" },
        { _sha1, "PBKDF2-HMAC-SHA1" },
        { "$pbkdf2-sha256$i=599999$c2hhMjU2c2FsdHNoYTI1Ng$" + new string('Q', 43), "fewer than 600,000 iterations" },
    };

    public static TheoryData<string> HostRequirements => ["RequireAuthorization", "RequirePermissionPolicies", "RequireRole", "RequireClaim"];

    static DashboardBasicAuthStartupTests()
    {
        ApiKeySecrets.AddPassword(_plainText, "configured in plain text");
        ApiKeySecrets.AddPasswordHash(_argon2, "configured as Argon2");
        ApiKeySecrets.AddPasswordHash(_sha1, "configured as PBKDF2-HMAC-SHA1");
    }

    [Theory]
    [MemberData(nameof(UnsupportedPasswords))]
    [Trait("Req", "REQ-334")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "TECH-94")]
    [Trait("Req", "NFR-41")]
    public async Task APasswordThatIsNotASupportedHash_FailsTheStart_BeforeTheUnreachableStoreIsContacted_NamingTheUser(string configured, string problem)
    {
        var store = new ConcurrentQueue<string>();
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(),
            b => b.UseStore(_ => new RecordingJobStore(store) { Unreachable = new TimeoutException("The store did not answer.") }),
            (s, events) => s.AddSingleton<INodeStartupStep>(new RecordingStep(NodeStartupStage.NeedsNoStore, events)),
            recordingStore: false,
            configuration: Users((BasicAuthUser.Alice.Name, BasicAuthUser.Alice.Hash, "Operate"), ("bob", configured, null)));

        var failure = await app.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Contain($"the password of the user \"bob\" ({_section}:Users:1) is not a supported salted hash")
            .And.Contain(problem)
            .And.Contain("DashboardPasswordHash.Create(")
            .And.Contain("/jobs");
        app.State.Should().Be(NodeState.StartupFailed);
        store.Should().BeEmpty("the store is never created, so it is never contacted and nothing is migrated or written");
        app.Order.Should().ContainInOrder("step NeedsNoStore", "log NodeStartFailed");
        app.Order.Should().NotContain("log NodeRunning");
        app.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
        Secrets(configured).Should().AllSatisfy(secret =>
        {
            failure.ToString().Should().NotContain(secret, "the failure quotes nothing of the configured password");
            app.Logs.Entries.Select(ApiKeySecrets.Text).Should().NotContain(t => t.Contains(secret, StringComparison.Ordinal), "no log line holds it");
        });
    }

    [Fact]
    [Trait("Req", "REQ-334")]
    [Trait("Req", "REQ-303")]
    public async Task EveryPasswordASupportedHash_FromConfiguration_StartsTheNode_AndItsUsersSignIn()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(),
            configuration: Users((BasicAuthUser.Alice.Name, BasicAuthUser.Alice.Hash, "Operate"), (BasicAuthUser.Bob.Name, BasicAuthUser.Bob.Hash, null)));

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        (await AccessAsync(app, BasicAuthUser.Alice)).Should().Be(("alice", "operate", true));
        (await AccessAsync(app, BasicAuthUser.Bob)).Should().Be(("bob", "view", true), "a user configured without a permission can view");
        app.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            "  Dashboard: /jobs (basic authentication: 2 users, 1 can operate)");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-335")]
    [Trait("Req", "REQ-336")]
    public async Task TheCodesAction_RunsAfterConfiguration_AndCanAddUsersAndCorrectSettings()
    {
        var configuration = new Dictionary<string, string?>(Users(("bob", _plainText, null)))
        {
            [$"{_section}:MaxFailedLogins"] = "0",
            [$"{_section}:LoginLockoutWindow"] = "00:05:00",
        };
        DashboardBasicAuthOptions? seen = null;
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o =>
            {
                (o.Users.Single().Name, o.Users.Single().PasswordHash, o.MaxFailedLogins, o.LoginLockoutWindow)
                    .Should().Be(("bob", _plainText, 0, TimeSpan.FromMinutes(5)), "configuration was read first");
                o.Users.Clear();
                o.Users.Add(BasicAuthUser.Alice.Configured);
                o.MaxFailedLogins = 2;
                seen = o;
            }),
            configuration: configuration);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running, "the start checks the options after the code's action");
        seen!.MaxFailedLogins.Should().Be(2);
        (await AccessAsync(app, BasicAuthUser.Alice)).Should().Be(("alice", "operate", true));
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task UsersGivenOnlyInCode_SignIn_WithoutAddAuthorization()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Bob.Configured)),
            authorization: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running, "basic authentication needs none of the host's authorization services");
        (await AccessAsync(app, BasicAuthUser.Bob)).Should().Be(("bob", "view", true));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [Trait("Req", "REQ-334")]
    public async Task BasicAuthNotEnabled_TheCheckDoesNotRun_WhateverPasswordsAreConfigured(string environment)
    {
        await using var app = TestApp.Create(
            environment,
            a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy),
            configuration: Users(("bob", _plainText, null), ("", _argon2, "Nonsense")));

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-303")]
    public async Task InDevelopment_RequireBasicAuthAlone_GivesAnonymousRequestsNothing_AndLogsNoNotice()
    {
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Alice.Configured)).WithOperateProbe(),
            recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        var read = await app.GetAsync("/jobs/api/access");
        read.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        read.Headers.WwwAuthenticate.ToString().Should().Be(DashboardBasicAuth.Challenge);
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.WrittenAsync()).Should().Be(0);
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty("event 3000 is for a dashboard with no authorization requirement");
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-303")]
    public async Task OutsideDevelopment_RequireBasicAuthAlone_Starts_WithoutAllowAnonymous(string environment)
    {
        await using var app = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Alice.Configured)));

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        (await app.GetAsync("/jobs/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [Trait("Req", "REQ-342")]
    [Trait("Req", "INV-301")]
    public async Task WithAllowAnonymous_RequestsWithoutCredentialsView_NeverOperate_AndOneWarningNamesWhoCanOperate(string environment)
    {
        await using var app = TestApp.Create(
            environment,
            a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Alice.Configured)).AllowAnonymous().WithOperateProbe(),
            recordingStore: false);

        await app.StartAsync();

        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access"));
        (access.GetProperty("permission").GetString(), access.GetProperty("principal").ValueKind, access.GetProperty("authenticated").GetBoolean())
            .Should().Be(("view", System.Text.Json.JsonValueKind.Null, false));
        var operate = await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);
        operate.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "signing in may grant operate");
        operate.Headers.WwwAuthenticate.ToString().Should().Be(DashboardBasicAuth.Challenge);
        (await app.WrittenAsync()).Should().Be(0);
        var warning = app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("Basic-authentication users with operate permission can operate.");
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
        app.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            "  Dashboard: /jobs (basic authentication: 1 user, 1 can operate; anonymous requests can view)");
    }

    [Theory]
    [MemberData(nameof(HostRequirements))]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-12")]
    public async Task CombinedWithAHostRequirement_TheStartFails_BeforeTheStoreIsContacted(string requirement)
    {
        await using var app = TestApp.Create("Production", a =>
        {
            var dashboard = a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Alice.Configured));
            return requirement switch
            {
                "RequireAuthorization" => dashboard.RequireAuthorization(TestAuth.StaffPolicy),
                "RequirePermissionPolicies" => dashboard.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
                "RequireRole" => dashboard.RequireRole(DashboardPermission.Operate, "Admins"),
                _ => dashboard.RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, "operate"),
            };
        });

        var failure = await app.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Contain("/jobs requires basic authentication (RequireBasicAuth()) and also has an authorization requirement of the host's")
            .And.Contain("remove one of them");
        app.State.Should().Be(NodeState.StartupFailed);
        app.Order.Should().NotContain("store created");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task NoUsers_FailsTheStart_SayingWhereToAddThem()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth());

        var failure = await app.StartFailsAsync();

        failure.Message.Should().Contain("it has no user").And.Contain($"{_section}:Users");
        app.Order.Should().NotContain("store created");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [Trait("Req", "REQ-303")]
    public async Task NoUserCanOperate_LogsEvent3025_UnlessTheDashboardIsReadOnly(bool readOnly, int warnings)
    {
        await using var app = TestApp.Create("Production", a =>
        {
            var dashboard = a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Bob.Configured));
            return readOnly ? dashboard.ReadOnly() : dashboard;
        });

        await app.StartAsync();

        var logged = app.Logged("DashboardNoBasicAuthOperator");
        logged.Should().HaveCount(warnings);
        logged.Should().AllSatisfy(e => (e.EventId.Id, e.Level).Should().Be((3025, LogLevel.Warning)));
        app.Order.IndexOf("log NodeRunning").Should().BeGreaterThan(app.Order.IndexOf("log DashboardNoBasicAuthOperator"));
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task AUserCanOperate_LogsNoEvent3025()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o =>
        {
            o.Users.Add(BasicAuthUser.Alice.Configured);
            o.Users.Add(BasicAuthUser.Bob.Configured);
        }));

        await app.StartAsync();

        app.Logged("DashboardNoBasicAuthOperator").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task RequireBasicAuth_CalledTwice_Throws_AndAfterTheStart_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Production", a => dashboard = a.MapBellhopDashboard(TestApp.Path).RequireBasicAuth(o => o.Users.Add(BasicAuthUser.Bob.Configured)));

        var twice = () => dashboard!.RequireBasicAuth();
        twice.Should().Throw<InvalidOperationException>().WithMessage("RequireBasicAuth was called twice*call it once.");

        await app.StartAsync();

        var later = () => dashboard!.RequireBasicAuth();
        later.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
    }

    private static Dictionary<string, string?> Users(params (string Name, string Hash, string? Permission)[] users)
    {
        var configuration = new Dictionary<string, string?>();
        for (var i = 0; i < users.Length; i++)
        {
            configuration[$"{_section}:Users:{i}:Name"] = users[i].Name;
            configuration[$"{_section}:Users:{i}:PasswordHash"] = users[i].Hash;
            if (users[i].Permission is { } permission)
            {
                configuration[$"{_section}:Users:{i}:Permission"] = permission;
            }
        }

        return configuration;
    }

    // The configured text, and its salt and hash, which are longer than any scheme name or parameter list.
    private static IEnumerable<string> Secrets(string configured) =>
        new[] { configured }.Concat(configured.Split('$').Where(p => p.Length >= 16));

    private static async Task<(string? Principal, string? Permission, bool Authenticated)> AccessAsync(TestApp app, BasicAuthUser user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/jobs/api/access");
        request.Headers.TryAddWithoutValidation("Authorization", $"Basic {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user.Name}:{user.Password}"))}");
        using var response = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var access = await Json.ReadAsync(response);
        return (access.GetProperty("principal").GetString(), access.GetProperty("permission").GetString(), access.GetProperty("authenticated").GetBoolean());
    }
}
