using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// RequireApiKey() at the node's start: it adds a way in and protects nothing, so the start failure of an unprotected
/// dashboard only gains a sentence saying so, the open Development dashboard is unchanged, the summary says keys are
/// accepted, and it is configuration that cannot change once the host has started.
/// </summary>
public sealed class DashboardApiKeyStartupTests
{
    private const string _keysSentence = " API keys (RequireApiKey()) authenticate scripts but do not protect the pages, so the dashboard still needs one of these.";

    public static TheoryData<string> OtherEnvironments => ["Production", "Staging", "Custom"];

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "NFR-41")]
    public async Task OutsideDevelopment_RequireApiKeyAlone_FailsTheStart_WithREQ301sMessageAndOneSentenceMore(string environment)
    {
        await using var without = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path));
        await using var with = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).RequireApiKey());

        var plain = await without.StartFailsAsync();
        var failure = await with.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Be(plain.Message + _keysSentence);
        with.State.Should().Be(NodeState.StartupFailed);
        with.Order.Should().NotContain("store created");
        with.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    [Trait("Req", "SCN-300")]
    [Trait("Req", "REQ-301")]
    public async Task Scn300_WithRequireApiKey_TheMessageIsScn300sAndSaysKeysDoNotProtectThePages()
    {
        await using var app = TestApp.Create("Production", a => a.MapBellhopDashboard("/jobs").RequireApiKey());

        var failure = await app.StartFailsAsync();

        failure.Message.Should().Be(
            "The Bellhop dashboard at /jobs has no authorization requirement, and the environment is Production, not " +
            "Development, so the host does not start with it open to anyone. Protect it with an authorization requirement, " +
            "such as app.MapBellhopDashboard(\"/jobs\").RequireAuthorization(\"YourPolicy\") or .RequireBasicAuth(), or call " +
            ".AllowAnonymous() on it to let anonymous requests view it, read-only." + _keysSentence);
    }

    [Theory]
    [MemberData(nameof(OtherEnvironments))]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-305")]
    public async Task OutsideDevelopment_RequireApiKeyWithARequirementOrAllowAnonymous_Starts(string environment)
    {
        await using var guarded = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).RequireAuthorization(TestAuth.StaffPolicy).RequireApiKey());
        await using var anonymous = TestApp.Create(environment, a => a.MapBellhopDashboard(TestApp.Path).RequireApiKey().AllowAnonymous());

        await guarded.StartAsync();
        await anonymous.StartAsync();

        guarded.State.Should().Be(NodeState.Running);
        anonymous.State.Should().Be(NodeState.Running);
        anonymous.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-300")]
    [Trait("Req", "REQ-305")]
    public async Task InDevelopment_RequireApiKey_ChangesNeitherTheNoticeNorTheAnonymousGrant()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).RequireApiKey().WithOperateProbe(), recordingStore: false);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        var access = await Json.ReadAsync(await app.GetAsync("/jobs/api/access"));
        (access.GetProperty("permission").GetString(), access.GetProperty("principal").GetString(), access.GetProperty("authenticated").GetBoolean(), access.GetProperty("apiKeys").GetBoolean())
            .Should().Be(("operate", "anonymous", false, true));
        (await app.SendAsync(HttpMethod.Post, "/jobs" + Probes.OperateRoute)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var notice = app.Logged("DashboardOpenInDevelopment").Should().ContainSingle().Subject;
        notice.Message.Should().Contain("anonymous requests have operate permission");
        app.Logged("DashboardOpenToAnonymousViewers").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "NFR-41")]
    public async Task TheSummary_SaysApiKeysAreAccepted_OnlyWhereTheyAre()
    {
        await using var open = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path).RequireApiKey());
        await using var guarded = TestApp.Create("Production", a => a.MapBellhopDashboard("/ops/jobs/")
            .RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).RequireApiKey().ReadOnly());
        await using var without = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path));

        await open.StartAsync();
        await guarded.StartAsync();
        await without.StartAsync();

        open.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            "  Dashboard: /jobs (open in Development: anonymous requests have operate at a loopback host name; API keys accepted)");
        guarded.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain(
            "  Dashboard: /ops/jobs (authorization required; view policy BellhopView, operate policy BellhopOperate; API keys accepted; read-only)");
        without.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().NotContain("API keys");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    public async Task RequireApiKey_CalledTwice_IsHarmless_AndAfterTheStart_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path).RequireApiKey().RequireApiKey());

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        app.DashboardEndpoints().Should().OnlyContain(e => e.Metadata.GetOrderedMetadata<OwnCheckAllowAnonymous>().Count == 1);
        (await Json.ReadAsync(await app.GetAsync("/jobs/api/access"))).GetProperty("apiKeys").GetBoolean().Should().BeTrue();
        var later = () => dashboard!.RequireApiKey();
        later.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-301")]
    public async Task RequireApiKey_ChangesNoEndpointsProtection_AndWithoutItNoEndpointLetsKeysPast()
    {
        await using var without = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequireAuthorization(TestAuth.StaffPolicy));
        await using var with = TestApp.Create("Production", a => a.MapBellhopDashboard(TestApp.Path).AllowAnonymous().RequireAuthorization(TestAuth.StaffPolicy).RequireApiKey());
        await without.StartAsync();
        await with.StartAsync();

        with.DashboardEndpoints().Select(e => (e.RoutePattern.RawText, e.Metadata.GetRequiredMetadata<EndpointProtection>()))
            .Should().Equal(without.DashboardEndpoints().Select(e => (e.RoutePattern.RawText, e.Metadata.GetRequiredMetadata<EndpointProtection>())),
                "the access rules never see the marker");
        without.DashboardEndpoints().Should().OnlyContain(e => e.Metadata.GetOrderedMetadata<OwnCheckAllowAnonymous>().Count == 0);
        with.DashboardEndpoints().Should().AllSatisfy(e =>
        {
            e.Metadata.GetOrderedMetadata<OwnCheckAllowAnonymous>().Should().ContainSingle(e.DisplayName);
            e.Metadata.GetOrderedMetadata<IAllowAnonymous>().Should().Contain(m => m.GetType() != typeof(OwnCheckAllowAnonymous), "AllowAnonymous() stays");
        });
        with.Logged("DashboardOpenToAnonymousViewers").Should().ContainSingle();
        with.Logged("DashboardOpenToAnonymousViewers").Single().Message.Should().Be(without.Logged("DashboardOpenToAnonymousViewers").Single().Message);
        with.Logged("NodeRunning").Single().Level.Should().Be(LogLevel.Information);
    }
}
