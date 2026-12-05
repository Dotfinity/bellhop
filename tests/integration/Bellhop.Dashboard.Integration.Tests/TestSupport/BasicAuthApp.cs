using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A dashboard behind RequireBasicAuth() in Production, as <see cref="ApiKeyApp"/> runs one: at
/// <see cref="TestApp.Path"/> with the operate probe, on a fake clock and an in-memory store. The test server gives every
/// request the same unknown client address, so a request names its own in <see cref="AddressHeader"/>, which a middleware
/// sets before the dashboard reads it.
/// </summary>
internal sealed class BasicAuthApp : IAsyncDisposable
{
    public const string AddressHeader = "X-Test-Client-Address";

    /// <summary>The address a request comes from unless it names another.</summary>
    public const string Office = "203.0.113.10";

    /// <summary>Another address.</summary>
    public const string Home = "198.51.100.20";

    private BasicAuthApp(ApiKeyApp keys) => Keys = keys;

    /// <summary>The app as the API key tests drive it, to seed and present keys.</summary>
    public ApiKeyApp Keys { get; }

    public TestApp App => Keys.App;

    public FakeTimeProvider Clock => Keys.Clock;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="users">The configured users; alice (operate) and bob (view) when null.</param>
    /// <param name="options">Changes the options after the users are added, as the code's action does.</param>
    /// <param name="also">Adds to the mapping after RequireBasicAuth, such as AllowAnonymous() or ReadOnly().</param>
    /// <param name="apiKeys">Whether RequireApiKey() is added too.</param>
    /// <param name="shared">Another app whose clock and store this one uses, as a second node of the deployment.</param>
    public static async Task<BasicAuthApp> StartAsync(
        IEnumerable<BasicAuthUser>? users = null,
        Action<DashboardBasicAuthOptions>? options = null,
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder>? also = null,
        bool apiKeys = false,
        BasicAuthApp? shared = null)
    {
        var configured = (users ?? [BasicAuthUser.Alice, BasicAuthUser.Bob]).Select(u => u.Configured).ToList();
        var keys = await ApiKeyApp.StartAsync(
            d =>
            {
                var dashboard = (also ?? (b => b))(d.RequireBasicAuth(o =>
                {
                    foreach (var user in configured)
                    {
                        o.Users.Add(user);
                    }

                    options?.Invoke(o);
                }));
                return apiKeys ? dashboard.RequireApiKey() : dashboard;
            },
            shared: shared?.Keys,
            pipeline: UseClientAddress);
        return new BasicAuthApp(keys);
    }

    /// <summary>Sets the connection's remote address from <see cref="AddressHeader"/>, where a request names one.</summary>
    public static void UseClientAddress(WebApplication app) =>
        app.Use((context, next) =>
        {
            if (context.Request.Headers[AddressHeader] is [{ } address])
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(address);
            }

            return next(context);
        });

    /// <summary>The Authorization header's value for a Basic sign-in.</summary>
    public static string Basic(string name, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{password}"));

    /// <summary>
    /// Sends the request from <paramref name="address"/>, <see cref="Office"/> when null, with the Authorization header
    /// when one is given; any other than a GET carries <paramref name="body"/>, an empty JSON object when null.
    /// </summary>
    public async Task<(HttpStatusCode Status, string Body, string? Challenge)> SendAsync(
        HttpMethod method, string relative, string? authorization, string? address = null, string? body = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, TestApp.Path + relative);
        if (method != HttpMethod.Get)
        {
            request.Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json");
        }

        request.Headers.TryAddWithoutValidation(AddressHeader, address ?? Office);
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await App.Client.SendAsync(request, Ct);
        var challenge = response.Headers.WwwAuthenticate.Count == 0 ? null : string.Join(", ", response.Headers.GetValues("WWW-Authenticate"));
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct), challenge);
    }

    /// <summary><c>GET {path}/api/access</c>, signed in with the name and password.</summary>
    public Task<(HttpStatusCode Status, string Body, string? Challenge)> SignInAsync(string name, string password, string? address = null) =>
        SendAsync(HttpMethod.Get, "/api/access", Basic(name, password), address);

    /// <summary><c>GET {path}/api/access</c> as the user with its right password.</summary>
    public Task<(HttpStatusCode Status, string Body, string? Challenge)> SignInAsync(BasicAuthUser user, string? address = null) =>
        SignInAsync(user.Name, user.Password, address);

    /// <summary>The operate probe, signed in as the user with its right password.</summary>
    public Task<(HttpStatusCode Status, string Body, string? Challenge)> OperateAsync(BasicAuthUser user, string? address = null, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Post, Probes.OperateRoute, Basic(user.Name, user.Password), address, headers: headers);

    /// <summary>A failed sign-in, by the user's name with a wrong password, which must be refused.</summary>
    public async Task FailAsync(string name, string? address = null)
    {
        var (status, body, _) = await SignInAsync(name, BasicAuthUser.WrongPassword, address);
        status.Should().Be(HttpStatusCode.Unauthorized, "a wrong password for {0} is refused: {1}", name, body);
    }

    /// <summary>The access <c>GET {path}/api/access</c> answers the user with its right password, which must be 200.</summary>
    public async Task<JsonElement> AccessAsync(BasicAuthUser user, string? address = null)
    {
        var (status, body, _) = await SignInAsync(user, address);
        status.Should().Be(HttpStatusCode.OK, "{0} signs in from {1}: {2}", user, address ?? Office, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    public ValueTask DisposeAsync() => Keys.DisposeAsync();
}
