using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Two dashboard nodes over one store, as two nodes of a deployment share it: a key created on either authenticates on
/// the other at once, and one revoked or expired on either is refused on the other, since every node reads the keys
/// from the store on every request. Shared by every store's tests, so it uses only the dashboard's public surface: the
/// nodes are open Development dashboards accepting keys, whose anonymous requests operate.
/// </summary>
internal static class ApiKeyNodeChecks
{
    private const string _path = "/jobs";
    private const string _keyHeader = "Bellhop-Api-Key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="store">The store; the second node opens it again (<see cref="ConformanceStore.OpenNodeAsync"/>).</param>
    public static async Task AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOtherAsync(ConformanceStore store)
    {
        // One clock for both nodes, at the store's time, so a key expires on both at the same instant.
        var clock = new FakeTimeProvider(await store.Store.GetUtcNowAsync(Ct));
        await using var a = await StartAsync(store.Store, clock);
        await using var b = await StartAsync(await store.OpenNodeAsync(Ct), clock);

        var reports = await CreateAsync(a, "reports", "view", null);
        var ci = await CreateAsync(a, "ci", "operate", "never");
        var leaving = await CreateAsync(a, "leaving", "operate", null);
        // In whole seconds, so no store's time resolution moves it.
        var now = clock.GetUtcNow();
        var expiry = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddHours(1);
        var hourly = await CreateAsync(a, "hourly", "view", expiry.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        var fromB = await CreateAsync(b, "from-b", "operate", null);

        (await AccessAsync(b, reports)).Should().Be((HttpStatusCode.OK, "apikey:reports", "view"), "a key created on A authenticates on B");
        (await AccessAsync(b, ci)).Should().Be((HttpStatusCode.OK, "apikey:ci", "operate"));
        (await AccessAsync(b, hourly)).Should().Be((HttpStatusCode.OK, "apikey:hourly", "view"));
        (await AccessAsync(a, fromB)).Should().Be((HttpStatusCode.OK, "apikey:from-b", "operate"), "and one created on B on A");
        (await PauseAsync(b, ci)).Should().Be(HttpStatusCode.OK, "an operate key acts on B");
        (await PauseAsync(b, reports)).Should().Be(HttpStatusCode.Forbidden, "a view key does not");

        (await RevokeAsync(a, "leaving")).Should().BeTrue();
        (await AccessAsync(b, leaving)).Status.Should().Be(HttpStatusCode.Unauthorized, "a key revoked on A is refused on B at once");
        (await PauseAsync(b, leaving)).Should().Be(HttpStatusCode.Unauthorized);
        (await RevokeAsync(b, "from-b")).Should().BeTrue();
        (await AccessAsync(a, fromB)).Status.Should().Be(HttpStatusCode.Unauthorized, "a key revoked on B is refused on A");

        clock.Advance(expiry - clock.GetUtcNow());
        (await AccessAsync(b, hourly)).Status.Should().Be(HttpStatusCode.Unauthorized, "a key past its expiry is refused on B before any node marked it");
        (await ListAsync(a)).Should().Contain(("hourly", "expired"), "A marks it when its list is read");
        (await AccessAsync(b, hourly)).Status.Should().Be(HttpStatusCode.Unauthorized, "and once A marked it");
        (await ListAsync(b)).Should().Equal(("ci", "active"), ("from-b", "revoked"), ("hourly", "expired"), ("leaving", "revoked"), ("reports", "active"));

        (await AccessAsync(a, reports)).Status.Should().Be(HttpStatusCode.OK, "the other keys still authenticate on both");
        (await AccessAsync(b, reports)).Status.Should().Be(HttpStatusCode.OK);
        (await AccessAsync(a, ci)).Status.Should().Be(HttpStatusCode.OK);
        (await KeyedPostAsync(b, "/api/keys/create", ci, Body(("name", "minted"), ("scope", "operate")))).Should().Be(HttpStatusCode.Forbidden, "a key mints no key on either node");
        (await ListAsync(a)).Select(k => k.Name).Should().NotContain("minted");
    }

    private static async Task<WebApplication> StartAsync(IJobStore store, FakeTimeProvider clock)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        // Before AddBellhop, which only adds a clock when none is registered.
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b => b.UseStore(store).AddClient());
        var app = builder.Build();
        app.UseRouting();
        app.MapBellhopDashboard(_path).RequireApiKey();
        await app.StartAsync(Ct);
        return app;
    }

    private static async Task<string> CreateAsync(WebApplication node, string name, string scope, string? expiresAt)
    {
        var body = expiresAt is null ? Body(("name", name), ("scope", scope)) : Body(("name", name), ("scope", scope), ("expiresAt", expiresAt));
        var (status, text) = await SendAsync(node, HttpMethod.Post, "/api/keys/create", null, body);
        status.Should().Be(HttpStatusCode.OK, "creating {0} answered {1}", name, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("key").GetString()!;
    }

    private static async Task<bool> RevokeAsync(WebApplication node, string name)
    {
        var (status, text) = await SendAsync(node, HttpMethod.Post, "/api/keys/revoke", null, Body(("name", name)));
        status.Should().Be(HttpStatusCode.OK, "revoking {0} answered {1}", name, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("changed").GetBoolean();
    }

    private static async Task<(HttpStatusCode Status, string? Principal, string? Permission)> AccessAsync(WebApplication node, string key)
    {
        var (status, text) = await SendAsync(node, HttpMethod.Get, "/api/access", key, null);
        if (status != HttpStatusCode.OK)
        {
            return (status, null, null);
        }

        using var document = JsonDocument.Parse(text);
        return (status, document.RootElement.GetProperty("principal").GetString(), document.RootElement.GetProperty("permission").GetString());
    }

    private static async Task<List<(string Name, string State)>> ListAsync(WebApplication node)
    {
        var (status, text) = await SendAsync(node, HttpMethod.Get, "/api/keys", null, null);
        status.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);
        return [.. document.RootElement.GetProperty("keys").EnumerateArray().Select(k => (k.GetProperty("name").GetString()!, k.GetProperty("state").GetString()!))];
    }

    private static Task<HttpStatusCode> PauseAsync(WebApplication node, string key) => KeyedPostAsync(node, "/api/queues/pause", key, Body(("queue", "reports")));

    private static async Task<HttpStatusCode> KeyedPostAsync(WebApplication node, string relative, string key, string body) =>
        (await SendAsync(node, HttpMethod.Post, relative, key, body)).Status;

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(WebApplication node, HttpMethod method, string relative, string? key, string? body)
    {
        using var client = node.GetTestClient();
        using var request = new HttpRequestMessage(method, _path + relative);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(_keyHeader, key);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static string Body(params (string Name, string Value)[] properties) =>
        JsonSerializer.Serialize(properties.ToDictionary(p => p.Name, p => p.Value));
}
