using Bellhop.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Http;

/// <summary>
/// The redirect limits against a real server, through registrations whose primary handler would follow redirects
/// itself: a plain AddHttpClient(name), and one configured, after UseForBellhopHttpJobs, with an HttpClientHandler or a
/// SocketsHttpHandler that allows automatic redirects. 127.0.0.1 and localhost are two host names of the one server,
/// both on the allowlist, so a redirect between them that was followed would reach it.
/// </summary>
public sealed class RedirectTransportTests
{
    public static TheoryData<string> Registrations => new("plain", "client-handler", "sockets-handler", HttpRequestJob.DefaultClientName);

    private static HttpJobHarness Harness(int maxRedirects) =>
        HttpJobHarness.Create(["127.0.0.1", "localhost"], maxRedirects, services =>
        {
            services.AddHttpClient("plain").UseForBellhopHttpJobs();
            services.AddHttpClient("client-handler").UseForBellhopHttpJobs()
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 50 });
            services.AddHttpClient("sockets-handler").UseForBellhopHttpJobs()
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 50 });

            // The default registration as AddHttpJobs leaves it, not the harness's recording one.
            services.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        });

    private static HttpRequestJob Job(LocalHttpServer server, string client, IReadOnlyList<int>? accepted = null) =>
        new() { Url = server.Url("/start"), ClientName = client, AcceptedStatusCodes = accepted ?? [] };

    [Theory]
    [Trait("Req", "INV-403")]
    [MemberData(nameof(Registrations))]
    public async Task MaxRedirectsThree_ARedirectToAnotherHostOfTheAllowlist_IsNotFollowed_AndIsTheResponse(string client)
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target == "/start"
            ? e.RedirectAsync(302, $"http://localhost:{e.Request.Host!.Split(':')[1]}/next")
            : e.RespondAsync(200, "followed"));
        await using var harness = Harness(maxRedirects: 3);

        var failure = await FluentActions.Awaiting(() => harness.RunAsync(Job(server, client))).Should().ThrowAsync<HttpRequestJobException>();
        var accepted = await harness.RunAsync(Job(server, client, accepted: [302]));

        failure.Which.StatusCode.Should().Be(302);
        accepted.StatusCode.Should().Be(302);
        server.Requests.Select(r => (r.Target, r.Host)).Should().Equal(("/start", $"127.0.0.1:{server.Port}"), ("/start", $"127.0.0.1:{server.Port}"));
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-416")]
    [MemberData(nameof(Registrations))]
    public async Task NothingConfigured_ASameHostRedirect_IsNotFollowed(string client)
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target == "/start" ? e.RedirectAsync(302, "/next") : e.RespondAsync(200));
        await using var harness = Harness(maxRedirects: 0);

        (await FluentActions.Awaiting(() => harness.RunAsync(Job(server, client))).Should().ThrowAsync<HttpRequestJobException>()).Which.StatusCode.Should().Be(302);
        server.Requests.Select(r => r.Target).Should().Equal("/start");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [Trait("Req", "REQ-416")]
    [MemberData(nameof(Registrations))]
    public async Task MaxRedirectsTwo_TwoSameHostRedirectsAreFollowed_AndTheThirdOfAChainOfThreeIsTheResponse(string client)
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target switch
        {
            "/start" => e.RedirectAsync(302, "/hop1"),
            "/hop1" => e.RedirectAsync(301, "/hop2"),
            "/hop2" => e.Request.Headers.ContainsKey("X-Long") ? e.RedirectAsync(307, "/hop3") : e.RespondAsync(200, "arrived"),
            _ => e.RespondAsync(200, "too far"),
        });
        await using var harness = Harness(maxRedirects: 2);

        var arrived = await harness.RunAsync(Job(server, client));
        var tooFar = await FluentActions.Awaiting(() => harness.RunAsync(new HttpRequestJob
        {
            Url = server.Url("/start"),
            ClientName = client,
            Headers = new Dictionary<string, string> { ["X-Long"] = "1" },
        })).Should().ThrowAsync<HttpRequestJobException>();

        arrived.Body.Should().Be("arrived");
        tooFar.Which.StatusCode.Should().Be(307);
        server.Requests.Select(r => r.Target).Should().Equal("/start", "/hop1", "/hop2", "/start", "/hop1", "/hop2");
    }
}
