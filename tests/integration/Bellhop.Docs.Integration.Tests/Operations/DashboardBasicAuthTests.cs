using System.Net;
using System.Text;
using Bellhop.Docs.Snippets.Operations;
using Bellhop.Docs.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;

namespace Bellhop.Docs.Tests.Operations;

/// <summary>
/// The dashboard access page's basic authentication, on an application in Production: the page's program makes each hash,
/// the page's configuration, with those hashes in place of its placeholders, configures the users, and the page's
/// mapping protects the dashboard, so alice operates, support only views, and anyone else is asked to sign in.
/// </summary>
[Collection(typeof(ConsoleRedirection))]
public sealed class DashboardBasicAuthTests : IAsyncLifetime
{
    private const string _alicePassword = "docs-alice-pw-0b5e";
    private const string _supportPassword = "docs-support-pw-7d21";
    private const string _placeholder = "$pbkdf2-sha256$i=600000$<salt>$<hash>";

    private WebApplication? _app;
    private HttpClient? _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Http => _http!;

    public async ValueTask InitializeAsync()
    {
        var host = TestWebHost.Create("Production", b => b.AddClient());
        var json = PagesConfiguration();
        json.Split(_placeholder).Should().HaveCount(3, "the page shows one placeholder hash per user");
        var first = json.IndexOf(_placeholder, StringComparison.Ordinal);
        json = json[..first] + WritePasswordHash(_alicePassword) + json[(first + _placeholder.Length)..];
        json = json.Replace(_placeholder, WritePasswordHash(_supportPassword), StringComparison.Ordinal);
        host.Builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));

        _app = DashboardAccess.BuildWithBasicAuth(host.Builder);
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

    [Fact]
    [Trait("Req", "NFR-28")]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "TECH-94")]
    public async Task Alice_ReadsAndOperates()
    {
        (await SendAsync(HttpMethod.Get, "queues", "alice", _alicePassword)).Should().Be(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Post, "queues/pause", "alice", _alicePassword)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    [Trait("Req", "REQ-303")]
    public async Task Support_ConfiguredWithoutAPermission_ReadsButIsRefusedAnOperateAction()
    {
        (await SendAsync(HttpMethod.Get, "queues", "support", _supportPassword)).Should().Be(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Post, "queues/pause", "support", _supportPassword)).Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("alice", _supportPassword)]
    [InlineData("eve", _alicePassword)]
    [Trait("Req", "NFR-28")]
    [Trait("Req", "REQ-303")]
    public async Task AnyoneElse_IsAskedToSignIn(string? user, string? password)
    {
        using var request = Request(HttpMethod.Get, "queues", user, password);
        using var response = await Http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Be("Basic realm=\"Bellhop dashboard\", charset=\"UTF-8\"", "the page says a browser asks again");
    }

    [Fact]
    [Trait("Req", "TECH-94")]
    public void ThePasswordHashProgram_WithNoInput_SaysToTypeThePassword()
    {
        var run = () => WritePasswordHash(null);

        run.Should().Throw<InvalidOperationException>().WithMessage("Type the password, then press Enter.");
    }

    // The page's JSON example of the users and the lockout's settings.
    private static string PagesConfiguration()
    {
        var page = Repository.Read("docs/dashboard-access.md").Replace("\r\n", "\n", StringComparison.Ordinal);
        var section = page[page.IndexOf("## Basic authentication", StringComparison.Ordinal)..];
        var start = section.IndexOf("```json\n", StringComparison.Ordinal) + "```json\n".Length;
        return section[start..section.IndexOf("```", start, StringComparison.Ordinal)];
    }

    // Runs the page's program with the password as its input, and returns what it writes.
    private static string WritePasswordHash(string? password)
    {
        var (input, output) = (Console.In, Console.Out);
        using var written = new StringWriter();
        try
        {
            Console.SetIn(new StringReader(password is null ? string.Empty : password + Environment.NewLine));
            Console.SetOut(written);
            DashboardAccess.WritePasswordHash();
        }
        finally
        {
            Console.SetIn(input);
            Console.SetOut(output);
        }

        return written.ToString().TrimEnd();
    }

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string api, string user, string password)
    {
        using var request = Request(method, api, user, password);
        using var response = await Http.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static HttpRequestMessage Request(HttpMethod method, string api, string? user, string? password)
    {
        var request = new HttpRequestMessage(method, new Uri($"/jobs/api/{api}", UriKind.Relative));
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent("{\"queue\":\"default\"}", Encoding.UTF8, "application/json");
        }

        if (user is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        }

        return request;
    }
}
