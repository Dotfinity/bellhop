using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Serialization;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Launches;

/// <summary>
/// A launch editor registered with AddLaunchEditor: the launch page's JSON API names its module for its job type only,
/// what a module path may be, and when it can be registered.
/// </summary>
public sealed class DashboardLaunchEditorTests
{
    private const string _module = "/js/report-editor.js?v=3";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-324")]
    public async Task ARegisteredEditor_IsNamedForItsJobTypeOnly_AndEveryOtherTypeKeepsTheGeneratedForm()
    {
        await using var app = await StartAsync(d => d.AddLaunchEditor<LaunchForm>(_module));

        var editors = await EditorsAsync(app);

        editors[LaunchForm.StoredName].Should().Be(_module);
        editors.Where(e => e.Key != LaunchForm.StoredName).Should().NotBeEmpty().And.OnlyContain(e => e.Value == null);
    }

    [Fact]
    [Trait("Req", "REQ-324")]
    public async Task WithoutAnEditor_EveryTypeUsesTheGeneratedForm()
    {
        await using var app = await StartAsync(d => d);

        (await EditorsAsync(app)).Values.Should().OnlyContain(e => e == null);
    }

    [Fact]
    [Trait("Req", "REQ-324")]
    [Trait("Req", "REQ-319")]
    public async Task ALaunchOfATypeWithAnEditor_IsCheckedAgainstThePayloadsRules_AsAnyOther()
    {
        await using var app = await StartAsync(d => d.AddLaunchEditor<LaunchForm>(_module));
        var payload = JsonNode.Parse(LaunchForm.ValidJson)!.AsObject();
        payload["day"] = 99;
        var body = new JsonObject { ["jobName"] = LaunchForm.StoredName, ["payload"] = payload, ["mode"] = "now" }.ToJsonString();

        using var request = new HttpRequestMessage(HttpMethod.Post, TestApp.Path + "/api/launch") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        OperateApi.Operator.Apply(request);
        using var response = await app.App.Client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        problem.RootElement.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal("day");
    }

    public static TheoryData<string> RefusedPaths =>
    [
        "",
        "js/editor.js",
        "https://cdn.example/editor.js",
        "//cdn.example/editor.js",
        "/\\cdn.example/editor.js",
        "/js/my editor.js",
        "/js/editor.js\n",
        "/js/\u0001editor.js",
        "/" + new string('a', BellhopDashboardConventionBuilder.MaxLaunchEditorPathLength),
    ];

    [Theory]
    [MemberData(nameof(RefusedPaths))]
    [Trait("Req", "REQ-324")]
    public async Task AModulePathThatIsNotOneOnTheDashboardsOrigin_IsRefused(string path)
    {
        await using var app = Create(out var dashboard);

        var add = () => dashboard().AddLaunchEditor<LaunchForm>(path);

        add.Should().Throw<ArgumentException>().WithParameterName("modulePath");
        ((Action)(() => dashboard().AddLaunchEditor<LaunchForm>(null!))).Should().Throw<ArgumentNullException>();
        dashboard().AddLaunchEditor<LaunchForm>("/" + new string('a', BellhopDashboardConventionBuilder.MaxLaunchEditorPathLength - 1));
    }

    [Fact]
    [Trait("Req", "REQ-324")]
    public async Task AnEditorForATypeNotRegistered_ASecondEditorForAType_OrOneAfterTheStart_IsRefused()
    {
        await using var app = Create(out var dashboard);

        ((Action)(() => dashboard().AddLaunchEditor<OpenJob>(_module))).Should().Throw<InvalidOperationException>().WithMessage("*not registered on this node*");
        dashboard().AddLaunchEditor<LaunchForm>(_module);
        ((Action)(() => dashboard().AddLaunchEditor<LaunchForm>("/js/other.js"))).Should().Throw<InvalidOperationException>().WithMessage("*called twice*");
        await app.StartAsync();
        ((Action)(() => dashboard().AddLaunchEditor<SendWelcomeEmail>(_module))).Should().Throw<InvalidOperationException>().WithMessage("*before the host starts*");
    }

    private static Task<OverviewApp> StartAsync(Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder> editors) =>
        OverviewApp.StartAsync(
            b => b.AddJob<LaunchForm, NoopHandler<LaunchForm>>().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>()
                .Services.AddSingleton<IJobSerializer>(LaunchMetadata.Serializer(LaunchMetadata.Reflection)),
            protect: d => editors(d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy)),
            environment: "Production");

    private static TestApp Create(out Func<BellhopDashboardConventionBuilder> dashboard)
    {
        BellhopDashboardConventionBuilder? mapped = null;
        var app = TestApp.Create(
            "Development",
            a => mapped = a.MapBellhopDashboard(TestApp.Path),
            b => b.AddJob<LaunchForm, NoopHandler<LaunchForm>>().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>());
        dashboard = () => mapped!;
        return app;
    }

    private static async Task<Dictionary<string, string?>> EditorsAsync(OverviewApp app)
    {
        using var response = await app.App.GetAsync(TestApp.Path + "/api/launch", OperateApi.Viewer);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("jobTypes").EnumerateArray().ToDictionary(
            t => t.GetProperty("name").GetString()!,
            t => t.GetProperty("editor").ValueKind == JsonValueKind.Null ? null : t.GetProperty("editor").GetString());
    }
}
