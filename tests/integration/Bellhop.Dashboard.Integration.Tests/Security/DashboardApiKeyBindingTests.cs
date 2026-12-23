using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Hosting;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// A key belongs to the dashboard it was created on: one host maps two dashboards over one store, both accepting keys,
/// and a key created on one neither authenticates on the other, nor is listed or revocable there, while it keeps
/// working where it was created. Names stay unique across both, and a read-only dashboard refuses every operate action
/// whatever a key's scope.
/// </summary>
public sealed class DashboardApiKeyBindingTests
{
    private const string _ops = "/ops";
    private const string _support = "/support";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    public async Task AnOperateKeyCreatedOnOneDashboard_IsRefusedOnTheOther_NotListedOrRevocableThere_AndKeepsWorkingWhereItWasCreated(bool supportReadOnly)
    {
        await using var app = await StartAsync(supportReadOnly);
        var store = app.App.Services.GetRequiredService<IJobStore>();
        var ci = await CreateKeyAsync(app, _ops, "ci");

        (await AccessAsync(app, _ops, ci)).GetProperty("principal").GetString().Should().Be("apikey:ci");
        (await SendAsync(app, HttpMethod.Post, _ops + Probes.OperateRoute, key: ci)).Status.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(1);

        var read = await SendAsync(app, HttpMethod.Get, _support + "/api/access", key: ci);
        var operate = await SendAsync(app, HttpMethod.Post, _support + Probes.OperateRoute, key: ci);

        (read.Status, ApiKeyApp.Detail(read.Body)).Should().Be(
            (HttpStatusCode.Unauthorized, MappedDashboard.ApiKeyNotValid), "a key of another dashboard is answered as an unknown key");
        (operate.Status, ApiKeyApp.Detail(operate.Body)).Should().Be((HttpStatusCode.Unauthorized, MappedDashboard.ApiKeyNotValid));
        (await app.WrittenAsync()).Should().Be(1, "the other dashboard performed nothing for the key");
        app.Logged("DashboardRequestRefused").Select(e => e.Value("Reason")).Should().HaveCount(2)
            .And.AllBeEquivalentTo("the API key \"ci\" was created on another dashboard", "only the Debug log says why, naming the key by its name");

        (await ListedNamesAsync(app, _support)).Should().BeEmpty("the other dashboard lists only its own keys");
        (await ListedNamesAsync(app, _ops)).Should().Equal("ci");

        var revoke = await SendAsync(app, HttpMethod.Post, _support + "/api/keys/revoke", ApiKeyApp.Operator, body: OperateApiChecks.Body(("name", "ci")));
        if (supportReadOnly)
        {
            (revoke.Status, ApiKeyApp.Detail(revoke.Body)).Should().Be((HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal));
        }
        else
        {
            (revoke.Status, ApiKeyApp.Detail(revoke.Body)).Should().Be(
                (HttpStatusCode.NotFound, DashboardApiKeys.UnknownKey), "another dashboard's key is answered as one that is not stored");
        }

        (await store.AllApiKeysAsync(Ct, _ops, _support)).Should().ContainSingle().Which.Should().Match<ApiKeyInfo>(
            k => k.Name == "ci" && k.State == ApiKeyState.Active && k.Dashboard == _ops, "the other dashboard changed nothing");
        (await AccessAsync(app, _ops, ci)).GetProperty("permission").GetString().Should().Be("operate", "the key still works where it was created");
        (await SendAsync(app, HttpMethod.Post, _ops + Probes.OperateRoute, key: ci)).Status.Should().Be(HttpStatusCode.NoContent);
        (await app.WrittenAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-337")]
    public async Task AKeyCreatedOnTheSecondDashboard_WorksThere_WithinItsReadOnlySetting_AndIsRefusedOnTheFirst(bool supportReadOnly)
    {
        await using var app = await StartAsync(supportReadOnly);
        // A read-only dashboard creates no key, so its key is stored directly, as one created there before it was made
        // read-only.
        var helpdesk = supportReadOnly ? await SeedAsync(app, "helpdesk", _support) : await CreateKeyAsync(app, _support, "helpdesk");

        var access = await AccessAsync(app, _support, helpdesk);
        (access.GetProperty("principal").GetString(), access.GetProperty("permission").GetString(), access.GetProperty("readOnly").GetBoolean())
            .Should().Be(("apikey:helpdesk", "operate", supportReadOnly));
        var probe = await SendAsync(app, HttpMethod.Post, _support + Probes.OperateRoute, key: helpdesk);
        if (supportReadOnly)
        {
            (probe.Status, ApiKeyApp.Detail(probe.Body)).Should().Be(
                (HttpStatusCode.Forbidden, MappedDashboard.ReadOnlyRefusal), "the dashboard's read-only setting wins over the key's scope");
            (await app.WrittenAsync()).Should().Be(0);
        }
        else
        {
            probe.Status.Should().Be(HttpStatusCode.NoContent);
            (await app.WrittenAsync()).Should().Be(1);
        }

        (await SendAsync(app, HttpMethod.Get, _ops + "/api/access", key: helpdesk)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(app, HttpMethod.Post, _ops + Probes.OperateRoute, key: helpdesk)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await ListedNamesAsync(app, _ops)).Should().BeEmpty();
        (await ListedNamesAsync(app, _support)).Should().Equal("helpdesk");
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-305")]
    public async Task ANameHeldOnOneDashboard_CannotBeCreatedOnTheOther_SoApikeyAndANameStillMeanOneKey()
    {
        await using var app = await StartAsync(supportReadOnly: false);
        await CreateKeyAsync(app, _ops, "ci");

        var (status, body) = await SendAsync(
            app, HttpMethod.Post, _support + "/api/keys/create", ApiKeyApp.Operator, body: ApiKeyApp.CreateBody("ci", "operate"));

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Conflict, DashboardApiKeys.NameTaken));
        (await app.App.Services.GetRequiredService<IJobStore>().AllApiKeysAsync(Ct, _ops, _support)).Should().ContainSingle()
            .Which.Dashboard.Should().Be(_ops);
    }

    /// <summary>
    /// The list does not rely on the store to read one dashboard's keys: over a store whose page holds every dashboard's
    /// keys, each dashboard lists only its own, and no page's next names another's, though the other's keys fill the
    /// store's page past the list's size.
    /// </summary>
    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-337")]
    public async Task OverAStoreThatIgnoresTheDashboardOfAKeysPage_EachDashboardListsOnlyItsOwnKeys_AndNoNextNamesAnothers()
    {
        await using var app = await StartAsync(supportReadOnly: false, ignoreTheDashboard: true);
        await SeedAsync(app, "ci", _ops);
        await SeedAsync(app, "release", _ops);
        for (var i = 0; i < DashboardApiKeys.PageSize; i++)
        {
            await SeedAsync(app, $"support-{i:D3}", _support);
        }

        var ops = await ListAsync(app, _ops);
        var support = await ListAsync(app, _support);

        ops.Names.Should().Equal(["ci", "release"], "the other dashboard's keys are dropped whatever the store returns");
        ops.Next.Should().BeNull("the store's page ended on another dashboard's key, which the list never names");
        support.Names.Should().NotBeEmpty().And.OnlyContain(static n => n.StartsWith("support-", StringComparison.Ordinal));
        support.Next.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-305")]
    public async Task RequireApiKey_OnADashboardWhosePathNoStoreCanKeepWithAKey_Throws()
    {
        var path = "/" + new string('a', NewApiKey.MaxDashboardLength);
        await using var app = TestApp.Create("Development");

        var refused = FluentActions.Invoking(() => app.App.MapBellhopDashboard(path).RequireApiKey())
            .Should().Throw<InvalidOperationException>().Which;

        refused.Message.Should().Contain("cannot accept API keys").And.Contain(NewApiKey.MaxDashboardLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// One host, one in-memory store: the dashboard at <see cref="_ops"/> and the one at <see cref="_support"/>, each behind
    /// the view and operate policies, accepting keys, with the operate probe.
    /// </summary>
    private static async Task<TestApp> StartAsync(bool supportReadOnly, bool ignoreTheDashboard = false)
    {
        var app = TestApp.Create(
            "Production",
            a =>
            {
                ApiKeyApp.Protected(a.MapBellhopDashboard(_ops)).WithOperateProbe();
                var support = ApiKeyApp.Protected(a.MapBellhopDashboard(_support)).WithOperateProbe();
                return supportReadOnly ? support.ReadOnly() : support;
            },
            bellhop: ignoreTheDashboard
                ? b => b.UseStore(services => new DashboardFilterIgnoringStore(BellhopRegistration.CreateInMemoryStore(services), _ops, _support))
                : null,
            recordingStore: false);
        await app.StartAsync();
        return app;
    }

    private static async Task<string> SeedAsync(TestApp app, string name, string dashboard)
    {
        var key = ApiKeyText.Generate();
        ApiKeySecrets.Add(key);
        (await app.App.Services.GetRequiredService<IJobStore>().CreateApiKeyAsync(
            new NewApiKey
            {
                Name = name,
                Scope = ApiKeyScope.Operate,
                KeyHash = ApiKeySecrets.Hash(key),
                CreatedBy = "seed",
                Dashboard = dashboard,
                CreatedAt = app.App.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
            },
            Ct)).Should().BeTrue();
        return key;
    }

    private static async Task<string> CreateKeyAsync(TestApp app, string dashboard, string name)
    {
        var (status, body) = await SendAsync(
            app, HttpMethod.Post, dashboard + "/api/keys/create", ApiKeyApp.Operator, body: ApiKeyApp.CreateBody(name, "operate"));
        status.Should().Be(HttpStatusCode.OK, "creating the key {0} on {1} answered {2}", name, dashboard, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("key").GetString()!;
    }

    private static async Task<JsonElement> AccessAsync(TestApp app, string dashboard, string key)
    {
        var (status, body) = await SendAsync(app, HttpMethod.Get, dashboard + "/api/access", key: key);
        status.Should().Be(HttpStatusCode.OK, "the key authenticates on {0}: {1}", dashboard, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static async Task<List<string>> ListedNamesAsync(TestApp app, string dashboard) => (await ListAsync(app, dashboard)).Names;

    private static async Task<(List<string> Names, string? Next)> ListAsync(TestApp app, string dashboard)
    {
        var (status, body) = await SendAsync(app, HttpMethod.Get, dashboard + "/api/keys", ApiKeyApp.Viewer);
        status.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return (
            [.. document.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("name").GetString()!)],
            document.RootElement.GetProperty("next").GetString());
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        TestApp app, HttpMethod method, string path, Principal? principal = null, string? key = null, string? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
        {
            request.Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json");
        }

        principal?.Apply(request);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
        }

        using var response = await app.Client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
