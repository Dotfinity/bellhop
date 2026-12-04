using System.Collections.Concurrent;
using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Hosting;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Hosting;

public sealed class DashboardStartupTests
{
    public static TheoryData<string> OtherEnvironments => ["Production", "Staging", "Custom"];

    [Fact]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "SCN-301")]
    [Trait("Req", "REQ-18")]
    public async Task Development_NoAuthorization_IsOpenWithOperate_AndOneNotice()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).WithOperateProbe(), recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access"));
        access.GetProperty("permission").GetString().Should().Be("operate");
        access.GetProperty("principal").GetString().Should().Be("anonymous");
        access.GetProperty("authenticated").GetBoolean().Should().BeFalse();
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);

        // One notice per start, however many requests follow.
        await app.GetAsync("/jobs/api/access");
        var notice = app.Logged("DashboardOpenInDevelopment").Should().ContainSingle().Subject;
        notice.Level.Should().Be(LogLevel.Information);
        notice.Message.Should().Contain("/jobs").And.Contain("anonymous requests have operate permission").And.Contain("\"anonymous\"");
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
        app.Order.IndexOf("log DashboardOpenInDevelopment").Should().BeLessThan(app.Order.IndexOf("log NodeRunning"));
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    public async Task Development_AllowAnonymous_ChangesNothing()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().WithOperateProbe(), recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access"))).GetProperty("permission").GetString().Should().Be("operate");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        app.Logged("DashboardOpenInDevelopment").Should().ContainSingle();
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    public async Task Development_WithRequireAuthorization_GrantsNothing_AndChallengesAnonymousRequests()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy));

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        (await app.GetAsync("/jobs/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-41")]
    public async Task OutsideDevelopment_NoAuthorization_FailsTheStart_BeforeTheStoreIsContacted(string environment)
    {
        await using var app = TestApp.Create(
            environment,
            a => a.MapBellhopDashboard(TestApp.Path),
            services: (s, events) => s.AddSingleton<INodeStartupStep>(new RecordingStep(NodeStartupStage.NeedsNoStore, events)));

        var failure = await app.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Contain("/jobs")
            .And.Contain($"the environment is {environment}, not Development")
            .And.Contain(".RequireAuthorization(")
            .And.Contain(".AllowAnonymous()");
        app.State.Should().Be(NodeState.StartupFailed);
        app.Order.Should().NotContain("store created").And.NotContain("store GetSchemaAsync");
        app.Order.Should().ContainInOrder("step NeedsNoStore", "log NodeStartFailed");
        app.Order.Should().NotContain("log NodeRunning");
        app.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "SCN-300")]
    [Trait("Req", "REQ-301")]
    public async Task Scn300_ProductionDashboardWithoutAuth_RefusesToStart()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard("/jobs"));

        var failure = await app.StartFailsAsync();

        app.State.Should().Be(NodeState.StartupFailed);
        failure.Message.Should().Be(
            "The Bellhop dashboard at /jobs has no authorization requirement, and the environment is Production, not " +
            "Development, so the host does not start with it open to anyone. Protect it with an authorization requirement, " +
            "such as app.MapBellhopDashboard(\"/jobs\").RequireAuthorization(\"YourPolicy\") or .RequireBasicAuth(), or call " +
            ".AllowAnonymous() on it to let anonymous requests view it, read-only.");
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    public async Task OutsideDevelopment_RequireAuthorizationOrAllowAnonymous_Starts(string environment)
    {
        await using var protectedApp = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy));
        await using var anonymousApp = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous());
        await using var policiesApp = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path)
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy));

        await protectedApp.StartAsync();
        await anonymousApp.StartAsync();
        await policiesApp.StartAsync();

        protectedApp.State.Should().Be(NodeState.Running);
        anonymousApp.State.Should().Be(NodeState.Running);
        policiesApp.State.Should().Be(NodeState.Running);
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-51")]
    public async Task NotMapped_TheCheckDoesNotRun(string environment)
    {
        await using var app = TestApp.Create(environment, bellhop: b => b.AddClient());

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-342")]
    public async Task OutsideDevelopment_AllowAnonymous_GrantsViewOnly_AndOneWarning(string environment)
    {
        await using var app = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().WithOperateProbe(), recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access"));
        access.GetProperty("permission").GetString().Should().Be("view");
        access.GetProperty("principal").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        (await app.GetAsync("/jobs/api/openapi.json")).StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);

        await app.GetAsync("/jobs/api/access");
        var warning = app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("/jobs").And.Contain("open to anonymous viewers").And.Contain("No request can operate");
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
        app.Order.IndexOf("log DashboardOpenToAnonymousViewers").Should().BeLessThan(app.Order.IndexOf("log NodeRunning"));
    }

    [Fact]
    [Trait("Req", "REQ-342")]
    public async Task AllowAnonymousWithRequireAuthorization_AnonymousView_SignedInStaffOperate()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequireAuthorization(TestAuth.StaffPolicy).WithOperateProbe(),
            recordingStore: false);
        await app.StartAsync();

        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access"))).GetProperty("permission").GetString().Should().Be("view");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("vic"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);

        var staff = new Principal("olga", TestAuth.Staff);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", staff))).GetProperty("permission").GetString().Should().Be("operate");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, staff)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);
        app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle()
            .Which.Message.Should().Contain("Signed-in requests that pass its authorization requirement can operate.");
    }

    [Fact]
    [Trait("Req", "REQ-342")]
    [Trait("Req", "INV-301")]
    public async Task AllowAnonymousWithAPolicyAnonymousRequestsPass_AnonymousRequestsStillOnlyView()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequireAuthorization(TestAuth.AnyonePolicy).WithOperateProbe(),
            recordingStore: false);
        await app.StartAsync();

        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access"));
        access.GetProperty("permission").GetString().Should().Be("view");
        access.GetProperty("principal").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.WrittenAsync()).Should().Be(0);
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("olga"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);
        app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle()
            .Which.Message.Should().Contain("never operate").And.Contain("Signed-in requests");
    }

    [Fact]
    [Trait("Req", "REQ-342")]
    public async Task AllowAnonymousWithPermissionPolicies_WarningNamesTheOperatePolicy()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            recordingStore: false);
        await app.StartAsync();

        app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle()
            .Which.Message.Should().Contain($"Signed-in requests that pass its operate policy {TestAuth.OperatePolicy} can operate.");
    }

    [Fact]
    [Trait("Req", "REQ-301")]
    public async Task FallbackPolicy_CountsAsARequirement_ThatGrantsViewOnly()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).WithOperateProbe(),
            services: (s, _) => s.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireClaim(TestAuth.ClaimType, TestAuth.Staff).Build()),
            recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        var staff = new Principal("olga", TestAuth.Staff);
        (await app.GetAsync("/jobs/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.GetAsync("/jobs/api/access", new Principal("vic"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", staff))).GetProperty("permission").GetString().Should().Be("view");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, staff)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);

        var warning = app.Logged("DashboardProtectedOnlyByFallbackPolicy").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.EventId.Id.Should().Be(3004);
        warning.Message.Should().Contain("/jobs").And.Contain("fallback authorization policy").And.Contain("never operate");
        app.Order.IndexOf("log DashboardProtectedOnlyByFallbackPolicy").Should().BeLessThan(app.Order.IndexOf("log NodeRunning"));
    }

    [Fact]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "INV-301")]
    public async Task FallbackPolicyRequiringAnyUser_DoesNotLetEverySignedInUserOperate()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).WithOperateProbe(),
            services: (s, _) => s.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser().Build()),
            recordingStore: false);
        await app.StartAsync();

        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("customer"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.WrittenAsync()).Should().Be(0);
        app.Logged("DashboardProtectedOnlyByFallbackPolicy").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-301")]
    public async Task FallbackPolicy_WithTheDashboardsOwnRequirement_IsNotUsedAndLogsNoWarning()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy).WithOperateProbe(),
            services: (s, _) => s.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser().Build()),
            recordingStore: false);
        await app.StartAsync();

        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("olga", TestAuth.Staff))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        app.Logged("DashboardProtectedOnlyByFallbackPolicy").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-18")]
    public async Task StartThatFailsAfterTheCheck_LogsNoNotice()
    {
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            services: (s, events) => s.AddSingleton<INodeStartupStep>(
                new RecordingStep(NodeStartupStage.ReadsStoredData, events, new InvalidOperationException("later check fails"))));

        var failure = await app.StartFailsAsync();

        failure.Message.Should().Be("later check fails");
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-18")]
    public async Task BeforeTheNodeOpensIt_TheDashboardAnswers503()
    {
        // A build-time tool never starts the node, so the dashboard stays closed while the server runs.
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            services: (s, _) => s.AddSingleton(new BuildTooling("GetDocument.Insider")));
        await app.StartAsync();

        var response = await app.GetAsync("/jobs/api/access");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        app.Logged("DashboardNotOpen").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    [Trait("Req", "REQ-54")]
    public async Task DashboardMapped_WithNothingRegistered_LogsNoDoNothingWarning()
    {
        await using var mapped = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path));
        await using var unmapped = TestApp.Create("Development");

        await mapped.StartAsync();
        await unmapped.StartAsync();

        mapped.Logged("NothingRegistered").Should().BeEmpty();
        unmapped.Logged("NothingRegistered").Should().ContainSingle();
        unmapped.Order.IndexOf("log NothingRegistered").Should().BeLessThan(unmapped.Order.IndexOf("log NodeRunning"));
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    public async Task TheDashboardCheck_RunsWithTheChecksThatNeedNoStore()
    {
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            services: (s, events) =>
            {
                s.AddSingleton<INodeStartupStep>(new RecordingStep(NodeStartupStage.NeedsNoStore, events));
                s.AddSingleton<INodeStartupStep>(new RecordingStep(NodeStartupStage.ReadsStoredData, events));
            });

        await app.StartAsync();

        app.Order.Should().ContainInOrder(
            "step NeedsNoStore", "store created", "store GetSchemaAsync", "step ReadsStoredData", "log DashboardOpenInDevelopment", "log NodeRunning");
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    public async Task Summary_NamesTheDashboardAndItsAccess()
    {
        await using var open = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path));
        await using var guarded = TestApp.Create("Production", a => a.MapBellhopDashboard("/ops/jobs/")
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).ReadOnly());

        await open.StartAsync();
        await guarded.StartAsync();

        var openSummary = open.Logged("NodeRunning").Should().ContainSingle().Subject.Message;
        openSummary.Should().Contain("dashboard yes").And.Contain("  Dashboard: /jobs (open in Development: anonymous requests have operate at a loopback host name)");
        guarded.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            "  Dashboard: /ops/jobs (authorization required; view policy BellhopView, operate policy BellhopOperate; read-only)");
    }

    [Fact]
    [Trait("Req", "REQ-302")]
    public async Task PermissionPolicyThatIsNotRegistered_FailsTheStart_BeforeTheStoreIsContacted()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequirePermissionPolicies("Missing", TestAuth.OperatePolicy));

        var failure = await app.StartFailsAsync();

        failure.Message.Should().Contain("The view policy \"Missing\" given to RequirePermissionPolicies").And.Contain("AddPolicy(\"Missing\"");
        app.Order.Should().NotContain("store created");
    }

    [Fact]
    [Trait("Req", "TECH-88")]
    public async Task RequireAuthorization_WithoutAuthorizationServices_FailsTheStart()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(), authorization: false);

        var failure = await app.StartFailsAsync();

        failure.Message.Should().Contain("(IAuthorizationService, IPolicyEvaluator, IAuthorizationMiddlewareResultHandler) are not registered")
            .And.Contain("AddAuthorization()");
        app.Order.Should().NotContain("store created");
    }

    [Fact]
    [Trait("Req", "REQ-51")]
    public void MapWithoutAddBellhop_Throws()
    {
        var create = () => TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), addBellhop: false);

        create.Should().Throw<InvalidOperationException>().WithMessage("MapBellhopDashboard needs Bellhop: call builder.Services.AddBellhop(...)*");
    }

    [Fact]
    [Trait("Req", "TECH-88")]
    public void MapOnARouteGroup_Throws()
    {
        var create = () => TestApp.Create("Development", a => a.MapGroup("/admin").MapBellhopDashboard(TestApp.Path));

        create.Should().Throw<InvalidOperationException>().WithMessage("*route group*app.MapBellhopDashboard(\"/admin/jobs\")*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("jobs")]
    [InlineData("/jobs/{tenant}")]
    [InlineData("/jobs/{**rest}")]
    [Trait("Req", "TECH-88")]
    public void MapWithAnInvalidPath_Throws(string pattern)
    {
        var create = () => TestApp.Create("Development", a => a.MapBellhopDashboard(pattern));

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Req", "REQ-301")]
    public async Task MapOrConfigureAfterTheNodeStarted_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path));
        await app.StartAsync();

        var map = () => app.App.MapBellhopDashboard("/later");
        var readOnly = () => dashboard!.ReadOnly();
        var convention = () => dashboard!.RequireAuthorization();

        map.Should().Throw<InvalidOperationException>().WithMessage("MapBellhopDashboard was called after the Bellhop node started*");
        readOnly.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
        convention.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
    }

    [Fact]
    [Trait("Req", "REQ-302")]
    public void RequirePermissionPolicies_Twice_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        _ = TestApp.Create("Production", a => dashboard = a.MapBellhopDashboard(TestApp.Path).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy));

        var again = () => dashboard!.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy);

        again.Should().Throw<InvalidOperationException>().WithMessage("RequirePermissionPolicies was called twice*");
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-342")]
    public async Task TwoDashboards_AreEachCheckedAndAnnounced()
    {
        await using var app = TestApp.Create("Production", a =>
        {
            a.MapBellhopDashboard("/public").AllowAnonymous();
            return a.MapBellhopDashboard("/ops").RequireAuthorization(TestAuth.StaffPolicy);
        });

        await app.StartAsync();

        app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle().Which.Message.Should().Contain("/public");
        (await app.GetAsync("/public/api/access")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.GetAsync("/ops/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        app.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            "Dashboard: /public (no authorization requirement: anonymous requests can view); /ops (authorization required)");
    }

    public static TheoryData<string> GrantKinds => ["role", "claim"];

    [Theory]
    [MemberData(nameof(GrantKinds))]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-306")]
    public async Task Development_RequireRoleOrRequireClaimAlone_GivesAnonymousRequestsNothing_AndLogsNoNotice(string kind)
    {
        await using var app = TestApp.Create("Development", a => GrantOperate(a.MapBellhopDashboard(TestApp.Path), kind).WithOperateProbe(), recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        (await app.GetAsync("/jobs/api/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.WrittenAsync()).Should().Be(0);
        app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-306")]
    public async Task OutsideDevelopment_RequireRoleOrRequireClaimAlone_Starts(string environment)
    {
        await using var roles = TestApp.Create(environment, a => GrantOperate(a.MapBellhopDashboard(TestApp.Path), "role"));
        await using var claims = TestApp.Create(environment, a => GrantOperate(a.MapBellhopDashboard(TestApp.Path), "claim"));
        await using var viewersOnly = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).RequireRole(DashboardPermission.View, "Support"));

        await roles.StartAsync();
        await claims.StartAsync();
        await viewersOnly.StartAsync();

        roles.State.Should().Be(NodeState.Running);
        claims.State.Should().Be(NodeState.Running);
        viewersOnly.State.Should().Be(NodeState.Running);
        foreach (var app in new[] { roles, claims, viewersOnly })
        {
            app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
            app.Logged("DashboardOpenInDevelopment").Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public async Task GrantsThatGiveOnlyView_LogThatNoRequestCanOperate_UnlessTheDashboardIsReadOnly()
    {
        await using var viewersOnly = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireAuthorization(TestAuth.StaffPolicy).RequireRole(DashboardPermission.View, "Support"));
        await using var readOnly = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireRole(DashboardPermission.View, "Support").ReadOnly());
        await using var operators = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireRole(DashboardPermission.View, "Support").RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType));

        await viewersOnly.StartAsync();
        await readOnly.StartAsync();
        await operators.StartAsync();

        var warning = viewersOnly.Logged("DashboardNoOperateGrant").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.EventId.Id.Should().Be(3016);
        warning.Message.Should().Contain("/jobs").And.Contain("No request can operate").And.Contain("ReadOnly()");
        viewersOnly.Order.IndexOf("log DashboardNoOperateGrant").Should().BeLessThan(viewersOnly.Order.IndexOf("log NodeRunning"));
        readOnly.Logged("DashboardNoOperateGrant").Should().BeEmpty();
        operators.Logged("DashboardNoOperateGrant").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-342")]
    [Trait("Req", "REQ-306")]
    public async Task AllowAnonymousWithRolesAndClaims_AnonymousRequestsView_AndTheWarningNamesWhoCanOperate()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous()
                .RequireRole(DashboardPermission.View, "Support")
                .RequireRole(DashboardPermission.Operate, "Admins", "Ops")
                .RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, "operate")
                .WithOperateProbe(),
            recordingStore: false);
        await app.StartAsync();

        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access"))).GetProperty("permission").GetString().Should().Be("view");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access", new Principal("sam")))).GetProperty("permission").GetString()
            .Should().Be("view", "a signed-in user without a grant has what anonymous requests have");
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute, new Principal("ada") { Roles = ["Ops"] })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);
        app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle().Which.Message.Should().Contain(
            $"Signed-in requests that have the role Admins or Ops, or that have the claim {TestAuth.ClaimType} with the value operate can operate.");
    }

    [Fact]
    [Trait("Req", "REQ-342")]
    [Trait("Req", "REQ-306")]
    public async Task AllowAnonymousWithViewGrantsOnly_TheWarningSaysNoRequestCanOperate()
    {
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequireClaim(DashboardPermission.View, TestAuth.ClaimType));
        await app.StartAsync();

        app.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle().Which.Message.Should().Contain(
            "No request can operate: none of the roles or claims given to the dashboard grants operate.");
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    [Trait("Req", "REQ-306")]
    public async Task Summary_NamesTheLevelEachRoleAndClaimGrants()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path)
            .RequireRole(DashboardPermission.View, "Support", "Admins")
            .RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, "operate")
            .RequireClaim(DashboardPermission.View, "scope"));

        await app.StartAsync();

        app.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            $"  Dashboard: /jobs (authorization required; view by role Support or Admins; operate by claim {TestAuth.ClaimType} with the value operate; view by claim scope)");
    }

    private static BellhopDashboardConventionBuilder GrantOperate(BellhopDashboardConventionBuilder dashboard, string kind) =>
        kind == "role" ? dashboard.RequireRole(DashboardPermission.Operate, "Admins") : dashboard.RequireClaim(DashboardPermission.Operate, TestAuth.ClaimType, "operate");
}

/// <summary>A startup step that records that it ran in the app's order, and fails when given a failure.</summary>
internal sealed class RecordingStep(NodeStartupStage stage, ConcurrentQueue<string> events, Exception? failure = null) : INodeStartupStep
{
    public NodeStartupStage Stage => stage;

    public Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        events.Enqueue($"step {stage}");
        return failure is null ? Task.CompletedTask : Task.FromException(failure);
    }
}
