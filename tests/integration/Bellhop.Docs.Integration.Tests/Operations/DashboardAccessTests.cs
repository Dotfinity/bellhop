using System.Net;
using System.Text;
using Bellhop.Docs.Snippets.Operations;
using Bellhop.Docs.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Bellhop.Docs.Tests.Operations;

/// <summary>
/// The dashboard access page's view and operate policies, on an application in Production: Support users view and are
/// refused every operate action, Admins operate, and an anonymous request is challenged.
/// </summary>
public sealed class DashboardAccessTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Http => _http!;

    public async ValueTask InitializeAsync()
    {
        var host = TestWebHost.Create("Production", b => b.AddClient());
        RoleAuth.Add(host.Builder.Services);
        _app = DashboardAccess.Build(host.Builder);
        await _app.StartAsync(Ct);
        _http = _app.GetTestClient();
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

    [Theory]
    [InlineData("Support")]
    [InlineData("Admins")]
    [Trait("Req", "NFR-28")]
    public async Task AViewerOrAnOperator_ReadsTheDashboard(string role)
    {
        (await SendAsync(HttpMethod.Get, "queues", "user", role)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public async Task ASupportUser_IsRefusedAnOperateAction()
    {
        (await SendAsync(HttpMethod.Post, "queues/pause", "sam", "Support")).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public async Task AnAdmin_Operates()
    {
        (await SendAsync(HttpMethod.Post, "queues/pause", "ada", "Admins")).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null, "", HttpStatusCode.Unauthorized)]
    [InlineData("eve", "Customers", HttpStatusCode.Forbidden)]
    [Trait("Req", "NFR-28")]
    public async Task ARequestInNeitherPolicy_IsChallengedWhenAnonymous_AndForbiddenWhenSignedIn(string? user, string roles, HttpStatusCode expected)
    {
        (await SendAsync(HttpMethod.Get, "queues", user, roles)).Should().Be(expected);
    }

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string api, string? user, params string[] roles)
    {
        using var request = new HttpRequestMessage(method, new Uri($"/jobs/api/{api}", UriKind.Relative));
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent("{\"queue\":\"default\"}", Encoding.UTF8, "application/json");
        }

        RoleAuth.SignIn(request, user, roles);
        using var response = await Http.SendAsync(request, Ct);
        return response.StatusCode;
    }
}
