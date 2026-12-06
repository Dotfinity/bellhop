using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Docs.Snippets.Operations;
using Bellhop.Docs.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Bellhop.Docs.Tests.Operations;

/// <summary>
/// The dashboard access page's API keys, on an application in Production: an Admin creates a key, the page's script reads
/// with it, a view key is refused an operate action and a key cannot create another, and once revoked the key is refused.
/// </summary>
public sealed class DashboardApiKeysTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Http => _http!;

    public async ValueTask InitializeAsync()
    {
        var host = TestWebHost.Create("Production", b => b.AddClient());
        RoleAuth.Add(host.Builder.Services);
        _app = DashboardAccess.BuildWithApiKeys(host.Builder);
        await _app.StartAsync(Ct);
        _http = _app.GetTestClient();
        _http.BaseAddress = new Uri(_http.BaseAddress!, "/jobs/api/");
    }

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "INV-307")]
    [Trait("Req", "INV-308")]
    public async Task AKeyAnAdminCreates_ReadsThroughThePagesScript_WithinItsScope_UntilItIsRevoked()
    {
        var key = await CreateViewKeyAsync("reports");

        var queues = await DashboardAccess.ReadQueuesAsync(Http, key, Ct);

        JsonDocument.Parse(queues).RootElement.TryGetProperty("queues", out _).Should().BeTrue();
        (await SendAsync("queues/pause", "{\"queue\":\"default\"}", key)).Should().Be(HttpStatusCode.Forbidden, "a view key cannot operate");
        (await SendAsync("keys/create", "{\"name\":\"more\",\"scope\":\"operate\"}", key)).Should().Be(HttpStatusCode.Forbidden, "a key never creates a key");
        (await SendAsync("queues/pause", "{\"queue\":\"default\"}", null)).Should().Be(HttpStatusCode.Unauthorized);

        (await SendAsync("keys/revoke", "{\"name\":\"reports\"}", null, admin: true)).Should().Be(HttpStatusCode.OK);

        var read = () => DashboardAccess.ReadQueuesAsync(Http, key, Ct);
        (await read.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<string> CreateViewKeyAsync(string name)
    {
        using var request = Post("keys/create", $"{{\"name\":\"{name}\",\"scope\":\"view\"}}");
        RoleAuth.SignIn(request, "ada", "Admins");
        using var response = await Http.SendAsync(request, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return created.RootElement.GetProperty("key").GetString()!;
    }

    private async Task<HttpStatusCode> SendAsync(string api, string body, string? key, bool admin = false)
    {
        using var request = Post(api, body);
        if (key is not null)
        {
            request.Headers.Add("Bellhop-Api-Key", key);
        }

        if (admin)
        {
            RoleAuth.SignIn(request, "ada", "Admins");
        }

        using var response = await Http.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static HttpRequestMessage Post(string api, string body) =>
        new(HttpMethod.Post, new Uri(api, UriKind.Relative)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
