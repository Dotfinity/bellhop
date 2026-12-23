using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A dashboard that accepts API keys, as a script and an operator use it: at <see cref="TestApp.Path"/> behind a view
/// and an operate policy unless the test protects it otherwise, with the operate probe, on a fake clock and an observed
/// in-memory store, the node registering the client so operate actions are performed.
/// </summary>
internal sealed class ApiKeyApp : IAsyncDisposable
{
    public const string Path = TestApp.Path;

    /// <summary>Passes the operate policy; the creator of the keys it creates.</summary>
    public static readonly Principal Operator = OperateApi.Operator;

    /// <summary>Passes only the view policy.</summary>
    public static readonly Principal Viewer = OperateApi.Viewer;

    private ApiKeyApp(OverviewApp app) => Overview = app;

    public OverviewApp Overview { get; }

    public TestApp App => Overview.App;

    public FakeTimeProvider Clock => Overview.Clock;

    /// <summary>The store itself, for reads and writes the observer does not count.</summary>
    public InMemoryJobStore Memory => Overview.Memory;

    /// <summary>The store as the node uses it, to fail or change what it answers.</summary>
    public ObservedStore Store => Overview.Store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Behind the view and operate policies, accepting API keys.</summary>
    public static BellhopDashboardConventionBuilder Protected(BellhopDashboardConventionBuilder dashboard) =>
        dashboard.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).RequireApiKey();

    /// <param name="protect">How the dashboard is mapped; <see cref="Protected"/> when null. The probe is added after it.</param>
    /// <param name="environment">The host's environment.</param>
    /// <param name="shared">Another app whose clock and store this one uses, as a second node of the deployment.</param>
    /// <param name="pipeline">Middleware added before routing, such as one that sets the client's address.</param>
    public static async Task<ApiKeyApp> StartAsync(
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder>? protect = null,
        string environment = "Production",
        ApiKeyApp? shared = null,
        Action<WebApplication>? pipeline = null) =>
        new(await OverviewApp.StartAsync(
            b => b.AddClient(),
            protect: d => (protect ?? Protected)(d).WithOperateProbe(),
            environment: environment,
            pipeline: pipeline,
            shared: shared?.Overview));

    /// <summary>The request, with the key in the key header when one is given, and any other headers.</summary>
    public async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method, string relative, Principal? principal = null, string? key = null, string? body = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, Path + relative);
        if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
            request.Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json");
        }

        principal?.Apply(request);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await App.Client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    public Task<(HttpStatusCode Status, string Body)> GetAsync(string relative, Principal? principal = null, string? key = null) =>
        SendAsync(HttpMethod.Get, relative, principal, key);

    public Task<(HttpStatusCode Status, string Body)> PostAsync(string relative, string body, Principal? principal = null, string? key = null) =>
        SendAsync(HttpMethod.Post, relative, principal, key, body);

    /// <summary>The create body; <paramref name="expiresAt"/> is left out when null.</summary>
    public static string CreateBody(string name, string scope, string? expiresAt = null) =>
        expiresAt is null
            ? OperateApiChecks.Body(("name", name), ("scope", scope))
            : OperateApiChecks.Body(("name", name), ("scope", scope), ("expiresAt", expiresAt));

    /// <summary>Creates a key as <paramref name="by"/>, the operator when null, and returns the answer, which must be 200.</summary>
    public async Task<JsonElement> CreateAsync(string name, string scope = "view", string? expiresAt = null, Principal? by = null)
    {
        var (status, body) = await PostAsync("/api/keys/create", CreateBody(name, scope, expiresAt), by ?? Operator);
        status.Should().Be(HttpStatusCode.OK, "creating the key {0} answered {1}", name, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>Creates a key and returns it.</summary>
    public async Task<string> CreateKeyAsync(string name, string scope = "view", string? expiresAt = null, Principal? by = null) =>
        (await CreateAsync(name, scope, expiresAt, by)).GetProperty("key").GetString()!;

    /// <summary>Revokes the key as <paramref name="by"/>, the operator when null, and returns whether it changed.</summary>
    public async Task<bool> RevokeAsync(string name, Principal? by = null)
    {
        var (status, body) = await PostAsync("/api/keys/revoke", OperateApiChecks.Body(("name", name)), by ?? Operator);
        status.Should().Be(HttpStatusCode.OK, "revoking the key {0} answered {1}", name, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("changed").GetBoolean();
    }

    /// <summary>The keys <c>GET /api/keys</c> lists, read as <paramref name="by"/>, the viewer when null.</summary>
    public async Task<List<JsonElement>> ListAsync(Principal? by = null)
    {
        var (status, body) = await GetAsync("/api/keys", by ?? Viewer);
        status.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.Clone())];
    }

    /// <summary>The state the list shows for the key.</summary>
    public async Task<string> ListedStateAsync(string name) =>
        (await ListAsync()).Should().ContainSingle(k => k.GetProperty("name").GetString() == name).Subject.GetProperty("state").GetString()!;

    /// <summary><c>GET /api/access</c> with the key, which must be served.</summary>
    public async Task<JsonElement> AccessAsync(string key)
    {
        var (status, body) = await GetAsync("/api/access", key: key);
        status.Should().Be(HttpStatusCode.OK, "the key authenticates: {0}", body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>The key records as the store holds them, read past the observer.</summary>
    public Task<IReadOnlyList<ApiKeyInfo>> StoredAsync() => Memory.AllApiKeysAsync(Ct);

    /// <summary>
    /// Stores a key directly, as one created earlier, where the dashboard may not create one, and returns it; created on
    /// this app's dashboard unless <paramref name="dashboard"/> names another.
    /// </summary>
    public async Task<string> SeedKeyAsync(string name, ApiKeyScope scope, DateTimeOffset? expiresAt = null, string dashboard = Path)
    {
        var key = ApiKeyText.Generate();
        ApiKeySecrets.Add(key);
        (await Memory.CreateApiKeyAsync(
            new NewApiKey
            {
                Name = name,
                Scope = scope,
                KeyHash = ApiKeySecrets.Hash(key),
                CreatedBy = "seed",
                Dashboard = dashboard,
                CreatedAt = Clock.GetUtcNow(),
                ExpiresAt = expiresAt,
            },
            Ct)).Should().BeTrue();
        return key;
    }

    /// <summary>The time as the create body gives it.</summary>
    public static string Text(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);

    /// <summary>A problem's detail.</summary>
    public static string Detail(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("detail").GetString()!;
    }

    public ValueTask DisposeAsync() => Overview.DisposeAsync();
}
