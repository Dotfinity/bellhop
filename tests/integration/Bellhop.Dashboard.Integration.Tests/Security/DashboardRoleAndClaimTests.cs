using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// RequireRole and RequireClaim over HTTP, with a test scheme that issues the roles and claims each test chooses: the
/// level each grants on pages, reads, the event stream and operate actions, the 403 of a principal without it, and the
/// ways a principal might try to get a level it was not given.
/// </summary>
public sealed class DashboardRoleAndClaimTests
{
    private const string _role = "role";
    private const string _claim = "claim";
    private const string _viewers = "jobs-view";
    private const string _operators = "jobs-operate";
    private const string _probePath = TestApp.Path + Probes.OperateRoute;
    private const string _queuePause = TestApp.Path + "/api/queues/pause";
    private const string _queueBody = "{\"queue\":\"default\"}";

    private static readonly string[] _reads = [TestApp.Path + "/", TestApp.Path + "/api/access", TestApp.Path + "/api/overview", TestApp.Path + "/api/jobs"];

    public static TheoryData<string> Kinds => [_role, _claim];

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    public async Task AViewGrant_ServesPagesReadsAndTheStream_AndRefusesEveryOperateActionWith403(string kind)
    {
        await using var app = await StartAsync(d => Grant(Grant(d, kind, DashboardPermission.View, _viewers), kind, DashboardPermission.Operate, _operators));
        var viewer = Holding("vic", kind, _viewers);

        foreach (var read in _reads)
        {
            (await app.GetAsync(read, viewer)).StatusCode.Should().Be(HttpStatusCode.OK, read);
        }

        using (var stream = await app.GetAsync(TestApp.Path + "/api/events", viewer))
        {
            stream.StatusCode.Should().Be(HttpStatusCode.OK);
            stream.Content.Headers.ContentType!.MediaType.Should().Be(EventStream.ContentType);
        }

        (await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/access", viewer))).GetProperty("permission").GetString().Should().Be("view");
        (await app.SendAsync(HttpMethod.Post, _probePath, viewer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.SendAsync(HttpMethod.Post, _queuePause, viewer, body: _queueBody)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);
        (await QueuePausedAsync(app, viewer)).Should().BeFalse("a refused action changes nothing");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-301")]
    public async Task AnOperateGrant_ServesPagesAndReads_AndPerformsOperateActions(string kind)
    {
        await using var app = await StartAsync(d => Grant(Grant(d, kind, DashboardPermission.View, _viewers), kind, DashboardPermission.Operate, _operators));
        var operatorPrincipal = Holding("olga", kind, _operators);

        foreach (var read in _reads)
        {
            (await app.GetAsync(read, operatorPrincipal)).StatusCode.Should().Be(HttpStatusCode.OK, read);
        }

        (await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/access", operatorPrincipal))).GetProperty("permission").GetString().Should().Be("operate");
        (await app.SendAsync(HttpMethod.Post, _probePath, operatorPrincipal)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.SendAsync(HttpMethod.Post, _queuePause, operatorPrincipal, body: _queueBody)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.WrittenAsync()).Should().Be(1);
        (await QueuePausedAsync(app, operatorPrincipal)).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-302")]
    public async Task ReadOnly_StillRefusesTheActionsOfAnOperateGrant(string kind)
    {
        await using var app = await StartAsync(d => Grant(d, kind, DashboardPermission.Operate, _operators).ReadOnly());
        var operatorPrincipal = Holding("olga", kind, _operators);

        var access = await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/access", operatorPrincipal));
        access.GetProperty("permission").GetString().Should().Be("operate");
        access.GetProperty("readOnly").GetBoolean().Should().BeTrue();
        (await app.SendAsync(HttpMethod.Post, _probePath, operatorPrincipal)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.SendAsync(HttpMethod.Post, _queuePause, operatorPrincipal, body: _queueBody)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-300")]
    public async Task APrincipalWithNoneOfTheGrants_Gets403OnEveryPageReadStreamAndAction(string kind)
    {
        await using var app = await StartAsync(d => Grant(Grant(d, kind, DashboardPermission.View, _viewers), kind, DashboardPermission.Operate, _operators));

        foreach (var principal in new[] { new Principal("nobody"), Holding("other", kind, "jobs-other") })
        {
            foreach (var read in _reads.Append(TestApp.Path + "/api/events"))
            {
                using var response = await app.GetAsync(read, principal);
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{principal} -> {read}");
            }

            (await app.SendAsync(HttpMethod.Post, _probePath, principal)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await app.SendAsync(HttpMethod.Post, _queuePause, principal, body: _queueBody)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await app.WrittenAsync()).Should().Be(0);
        (await app.GetAsync(TestApp.Path + "/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an anonymous request is challenged");
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public async Task AViewGrantAndAnOperateGrant_TogetherGiveOperate()
    {
        await using var app = await StartAsync(d => d
            .RequireRole(DashboardPermission.View, _viewers)
            .RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, _operators)
            .RequireRole(DashboardPermission.Operate, "jobs-admin"));

        var both = new Principal("olga", _operators) { Roles = [_viewers] };
        var twoRoles = new Principal("ada") { Roles = [_viewers, "jobs-admin"] };

        foreach (var principal in new[] { both, twoRoles })
        {
            (await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/access", principal))).GetProperty("permission").GetString().Should().Be("operate");
            (await app.SendAsync(HttpMethod.Post, _probePath, principal)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await app.WrittenAsync()).Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "TECH-88")]
    public async Task RoleAndClaimValues_AreMatchedCaseSensitively_AndClaimTypesInAnyCase_AsOnAControlEndpoint()
    {
        await using var app = TestApp.Create(
            "Production",
            a =>
            {
                a.MapPost("/control/role", () => Results.NoContent()).RequireAuthorization(p => p.RequireRole("Admins"));
                a.MapPost("/control/claim", () => Results.NoContent()).RequireAuthorization(p => p.RequireClaim("PERM", _operators));
                return a.MapBellhopDashboard(TestApp.Path)
                    .RequireRole(DashboardPermission.Operate, "Admins")
                    .RequireClaim(DashboardPermission.Operate, "PERM", _operators)
                    .WithOperateProbe();
            },
            recordingStore: false);
        await app.StartAsync();

        Principal[] principals =
        [
            new("exact") { Roles = ["Admins"] },
            new("lower") { Roles = ["admins"] },
            new("upper") { Roles = ["ADMINS"] },
            new("spaced") { Roles = [" Admins"] },
            new("claim", _operators),
            new("claim-upper", _operators.ToUpperInvariant()),
        ];
        var expected = new Dictionary<string, bool>
        {
            ["exact"] = true, ["lower"] = false, ["upper"] = false, ["spaced"] = false, ["claim"] = true, ["claim-upper"] = false,
        };

        foreach (var principal in principals)
        {
            var control = (await app.SendAsync(HttpMethod.Post, "/control/role", principal)).IsSuccessStatusCode
                || (await app.SendAsync(HttpMethod.Post, "/control/claim", principal)).IsSuccessStatusCode;
            var dashboard = await app.SendAsync(HttpMethod.Post, _probePath, principal);

            control.Should().Be(expected[principal.Name!], $"{principal} on the control endpoints");
            dashboard.IsSuccessStatusCode.Should().Be(control, $"{principal} is granted on the dashboard exactly where ASP.NET Core grants it");
            if (!dashboard.IsSuccessStatusCode)
            {
                dashboard.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }
        }

        (await app.WrittenAsync()).Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-301")]
    public async Task APrincipalWithTheRolesButNoAuthenticatedIdentity_IsGrantedNothing()
    {
        await using var guarded = await StartAsync(d => d.RequireRole(DashboardPermission.Operate, "Admins"));
        await using var viewers = await StartAsync(d => d.AllowAnonymous().RequireRole(DashboardPermission.Operate, "Admins"));
        await using var development = await StartAsync(d => d.RequireRole(DashboardPermission.Operate, "Admins"), "Development");

        // A default policy that anonymous requests pass leaves only the dashboard's own check between them and the role.
        await using var lenient = await StartAsync(
            d => d.RequireRole(DashboardPermission.Operate, "Admins"),
            services: s => s.AddAuthorizationBuilder().SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAssertion(_ => true).Build()));
        var impostor = Principal.Anonymous with { UnauthenticatedRoles = ["Admins"] };

        foreach (var app in new[] { guarded, development, lenient })
        {
            (await app.GetAsync(TestApp.Path + "/api/access", impostor)).IsSuccessStatusCode.Should().BeFalse();
            (await app.SendAsync(HttpMethod.Post, _probePath, impostor)).IsSuccessStatusCode.Should().BeFalse();
            (await app.WrittenAsync()).Should().Be(0);
        }

        var access = await Json.ReadAsync(await viewers.GetAsync(TestApp.Path + "/api/access", impostor));
        access.GetProperty("permission").GetString().Should().Be("view", "the anonymous grant, and no more");
        access.GetProperty("authenticated").GetBoolean().Should().BeFalse();
        (await viewers.SendAsync(HttpMethod.Post, _probePath, impostor)).IsSuccessStatusCode.Should().BeFalse();
        (await viewers.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "TECH-88")]
    public async Task RolesOnASecondIdentity_CountAsOnAControlEndpoint_AndActionsAreAttributedToTheSignedInIdentity()
    {
        await using var app = TestApp.Create(
            "Production",
            a =>
            {
                a.MapPost("/control/role", () => Results.NoContent()).RequireAuthorization(p => p.RequireRole("Admins"));
                return a.MapBellhopDashboard(TestApp.Path).RequireRole(DashboardPermission.Operate, "Admins").WithOperateProbe();
            },
            recordingStore: false);
        await app.StartAsync();

        // A claims transformation commonly adds the application's own roles on an identity of their own.
        var transformed = new Principal("olga") { UnauthenticatedRoles = ["Admins"] };

        (await app.SendAsync(HttpMethod.Post, "/control/role", transformed)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var access = await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/access", transformed));
        access.GetProperty("permission").GetString().Should().Be("operate");
        access.GetProperty("principal").GetString().Should().Be("olga");
        (await app.SendAsync(HttpMethod.Post, _probePath, transformed)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public async Task WithRequireAuthorization_EveryRequestMustPassIt_AndTheGrantsDecideTheLevel()
    {
        await using var app = await StartAsync(d => d
            .RequireAuthorization(TestAuth.StaffPolicy)
            .RequireRole(DashboardPermission.View, "Support")
            .RequireRole(DashboardPermission.Operate, "Admins"));

        await ExpectAsync(app, new Principal("ada") { Roles = ["Admins"] }, read: HttpStatusCode.Forbidden, operate: HttpStatusCode.Forbidden);
        await ExpectAsync(app, new Principal("sam", TestAuth.Staff), read: HttpStatusCode.Forbidden, operate: HttpStatusCode.Forbidden);
        await ExpectAsync(app, new Principal("vic", TestAuth.Staff) { Roles = ["Support"] }, read: HttpStatusCode.OK, operate: HttpStatusCode.Forbidden);
        await ExpectAsync(app, new Principal("olga", TestAuth.Staff) { Roles = ["Admins"] }, read: HttpStatusCode.OK, operate: HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "REQ-302")]
    public async Task WithPermissionPolicies_EachPolicyRoleAndClaimGivesItsLevel()
    {
        await using var app = await StartAsync(d => d
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy)
            .RequireRole(DashboardPermission.Operate, "Admins")
            .RequireClaim(DashboardPermission.View, TestAuth.ClaimType, _viewers));

        await ExpectAsync(app, new Principal("vic", "view"), read: HttpStatusCode.OK, operate: HttpStatusCode.Forbidden);
        await ExpectAsync(app, new Principal("val", _viewers), read: HttpStatusCode.OK, operate: HttpStatusCode.Forbidden);
        await ExpectAsync(app, new Principal("olga", "operate"), read: HttpStatusCode.OK, operate: HttpStatusCode.NoContent);
        await ExpectAsync(app, new Principal("ada") { Roles = ["Admins"] }, read: HttpStatusCode.OK, operate: HttpStatusCode.NoContent);
        await ExpectAsync(app, new Principal("both", "view") { Roles = ["Admins"] }, read: HttpStatusCode.OK, operate: HttpStatusCode.NoContent);
        await ExpectAsync(app, new Principal("nobody"), read: HttpStatusCode.Forbidden, operate: HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(3);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "TECH-88")]
    public async Task BehindARequirementOfAnotherScheme_GrantsJudgeThatSchemesPrincipal_AsOnAControlEndpoint()
    {
        const string strongStaff = "StrongStaff";
        await using var app = TestApp.Create(
            "Production",
            a =>
            {
                a.MapPost("/control/operate", () => Results.NoContent())
                    .RequireAuthorization(p => p.AddAuthenticationSchemes(TestAuth.StrongScheme).RequireClaim(TestAuth.ClaimType, TestAuth.Staff).RequireRole("Admins"));
                return a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(strongStaff).RequireRole(DashboardPermission.Operate, "Admins").WithOperateProbe();
            },
            services: (s, _) =>
            {
                TestAuth.AddStrongScheme(s);
                s.AddAuthorizationBuilder().AddPolicy(strongStaff, p => p.AddAuthenticationSchemes(TestAuth.StrongScheme).RequireClaim(TestAuth.ClaimType, TestAuth.Staff));
            },
            recordingStore: false);
        await app.StartAsync();

        // In Admins only through the default scheme, which the requirement does not authenticate.
        var mallory = new Principal("mallory") { Roles = ["Admins"] }.WithStrong(TestAuth.Staff);

        (await app.SendAsync(HttpMethod.Post, "/control/operate", mallory)).IsSuccessStatusCode.Should().BeFalse();
        (await app.GetAsync(TestApp.Path + "/api/access", mallory)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.SendAsync(HttpMethod.Post, _probePath, mallory)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "REQ-302")]
    public async Task APermissionPolicyOfAnotherScheme_LeavesTheRequirementsPrincipal_ForTheRoleGrantsJudgedAfterIt()
    {
        const string strongView = "StrongView";
        const string strongOperate = "StrongOperate";
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequirePermissionPolicies(strongView, strongOperate).RequireRole(DashboardPermission.Operate, "Admins").WithOperateProbe(),
            services: (s, _) =>
            {
                TestAuth.AddStrongScheme(s);
                s.AddAuthorizationBuilder()
                    .AddPolicy(strongView, p => p.AddAuthenticationSchemes(TestAuth.StrongScheme).RequireClaim(TestAuth.ClaimType, "view"))
                    .AddPolicy(strongOperate, p => p.AddAuthenticationSchemes(TestAuth.StrongScheme).RequireClaim(TestAuth.ClaimType, "operate"));
            },
            recordingStore: false);
        await app.StartAsync();

        // The operate policy authenticates the strong scheme, whose principal has no roles; the grant after it still
        // judges the default scheme's principal, which is in Admins.
        var ada = new Principal("ada") { Roles = ["Admins"] }.WithStrong("view");

        var access = await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/access", ada));
        access.GetProperty("permission").GetString().Should().Be("operate");
        access.GetProperty("principal").GetString().Should().Be("ada");
        (await app.SendAsync(HttpMethod.Post, _probePath, ada)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-301")]
    public async Task TheEventStream_OpensOnlyForAGrantedLevel_AndAReconnectWithoutTheRoleIsRefused()
    {
        await using var app = await StartAsync(d => d.RequireRole(DashboardPermission.View, "Support"));

        using (var opened = await app.GetAsync(TestApp.Path + "/api/events", new Principal("vic") { Roles = ["Support"] }))
        {
            opened.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The same user after the role was taken away: the browser's reconnect passes the access check again.
        using var reconnect = await app.GetAsync(TestApp.Path + "/api/events", new Principal("vic"));
        reconnect.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var anonymous = await app.GetAsync(TestApp.Path + "/api/events");
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(DashboardPermission.None)]
    [InlineData((DashboardPermission)3)]
    [InlineData((DashboardPermission)(-1))]
    [Trait("Req", "REQ-306")]
    public void AGrantOfNeitherViewNorOperate_Throws(DashboardPermission level)
    {
        var dashboard = Map();

        var role = () => dashboard.RequireRole(level, "Admins");
        var claim = () => dashboard.RequireClaim(level, "scope", "jobs");
        var anyClaim = () => dashboard.RequireClaim(level, "scope");

        role.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("permission");
        claim.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("permission");
        anyClaim.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("permission");
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public void RequireRole_WithNoRoleOrABlankOne_Throws()
    {
        var dashboard = Map();
        string[]?[] given = [null, [], [null!], [""], ["  "], ["Admins", " "]];

        foreach (var roles in given)
        {
            var grant = () => dashboard.RequireRole(DashboardPermission.View, roles!);

            grant.Should().Throw<ArgumentException>().WithParameterName(nameof(roles));
        }
    }

    [Theory]
    [InlineData(null, new[] { "jobs" }, "claimType")]
    [InlineData(" ", new[] { "jobs" }, "claimType")]
    [InlineData("scope", null, "allowedValues")]
    [InlineData("scope", new string[] { }, "allowedValues")]
    [InlineData("scope", new[] { "jobs", "" }, "allowedValues")]
    [Trait("Req", "REQ-306")]
    public void RequireClaim_WithABlankTypeOrValueOrAnEmptyListOfValues_Throws(string? claimType, string[]? values, string parameter)
    {
        var dashboard = Map();

        var grant = () => dashboard.RequireClaim(DashboardPermission.View, claimType!, values!);

        grant.Should().Throw<ArgumentException>().WithParameterName(parameter);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public async Task AGrant_KeepsTheRolesItWasGiven_WhenTheCallersArrayChangesLater()
    {
        string[] roles = ["Admins"];
        await using var app = await StartAsync(d => d.RequireRole(DashboardPermission.Operate, roles));
        roles[0] = "Everyone";

        (await app.SendAsync(HttpMethod.Post, _probePath, new Principal("eve") { Roles = ["Everyone"] })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.SendAsync(HttpMethod.Post, _probePath, new Principal("ada") { Roles = ["Admins"] })).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public async Task AGrantAfterTheNodeStarted_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Production", a => dashboard = a.MapBellhopDashboard(TestApp.Path).RequireRole(DashboardPermission.View, "Support"));
        await app.StartAsync();

        var role = () => dashboard!.RequireRole(DashboardPermission.Operate, "Admins");
        var claim = () => dashboard!.RequireClaim(DashboardPermission.Operate, "scope", "jobs");

        role.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
        claim.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
    }

    private static BellhopDashboardConventionBuilder Grant(BellhopDashboardConventionBuilder dashboard, string kind, DashboardPermission permission, string value) =>
        kind == _role ? dashboard.RequireRole(permission, value) : dashboard.RequireClaim(permission, TestAuth.ClaimType, value);

    private static Principal Holding(string name, string kind, string value) =>
        kind == _role ? new Principal(name) { Roles = [value] } : new Principal(name, value);

    private static BellhopDashboardConventionBuilder Map()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        _ = TestApp.Create("Production", a => dashboard = a.MapBellhopDashboard(TestApp.Path));
        return dashboard!;
    }

    private static async Task<TestApp> StartAsync(
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder> configure,
        string environment = "Production",
        Action<IServiceCollection>? services = null)
    {
        var app = TestApp.Create(
            environment,
            a => configure(a.MapBellhopDashboard(TestApp.Path)).WithOperateProbe(),
            DashboardAccessTests.SampleRegistrations,
            services: services is null ? null : (s, _) => services(s),
            recordingStore: false);
        await app.StartAsync();
        return app;
    }

    private static async Task ExpectAsync(TestApp app, Principal principal, HttpStatusCode read, HttpStatusCode operate)
    {
        (await app.GetAsync(TestApp.Path + "/api/access", principal)).StatusCode.Should().Be(read, principal.ToString());
        (await app.SendAsync(HttpMethod.Post, _probePath, principal)).StatusCode.Should().Be(operate, principal.ToString());
    }

    private static async Task<bool> QueuePausedAsync(TestApp app, Principal principal)
    {
        var queues = await Json.ReadAsync(await app.GetAsync(TestApp.Path + "/api/queues", principal));
        return queues.GetProperty("queues").EnumerateArray().Any(q => q.GetProperty("name").GetString() == "default" && q.GetProperty("paused").GetBoolean());
    }
}
