using Bellhop.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Http;

/// <summary>
/// A registration whose primary handler is one shared instance, already set not to follow redirects, keeps working once
/// that instance has sent a request: building its pipeline again, for another registration or after the handler
/// lifetime ends, writes nothing to the handler, which would refuse any write once started.
/// </summary>
public sealed class SharedPrimaryHandlerTests
{
    public static TheoryData<string> HandlerKinds => new("SocketsHttpHandler", "HttpClientHandler");

    private static HttpMessageHandler NoRedirects(string kind) =>
        kind == "SocketsHttpHandler" ? new SocketsHttpHandler { AllowAutoRedirect = false } : new HttpClientHandler { AllowAutoRedirect = false };

    [Theory]
    [Trait("Req", "INV-403")]
    [MemberData(nameof(HandlerKinds))]
    public async Task AHandlerSharedByTwoRegistrations_ThatHasSentARequest_StillServesTheSecond(string kind)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, "fine"));
        using var shared = NoRedirects(kind);
        await using var harness = HttpJobHarness.Create(["127.0.0.1"], configure: s =>
        {
            s.AddHttpClient("first").ConfigurePrimaryHttpMessageHandler(() => shared).UseForBellhopHttpJobs();
            s.AddHttpClient("second").ConfigurePrimaryHttpMessageHandler(() => shared).UseForBellhopHttpJobs();
        });

        var first = await harness.RunAsync(new HttpRequestJob { Url = server.Url("/one"), ClientName = "first" });
        var second = await harness.RunAsync(new HttpRequestJob { Url = server.Url("/two"), ClientName = "second" });

        (first.StatusCode, second.StatusCode).Should().Be((200, 200));
        server.Requests.Select(r => r.Target).Should().Equal("/one", "/two");
    }

    [Theory]
    [Trait("Req", "INV-403")]
    [MemberData(nameof(HandlerKinds))]
    public async Task AHandlerHandedOutAgainAfterItsLifetimeEnds_ThatHasSentARequest_StillServesTheRegistration(string kind)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, "fine"));
        using var shared = NoRedirects(kind);
        var builds = 0;
        await using var harness = HttpJobHarness.Create(["127.0.0.1"], configure: s => s
            .AddHttpClient("shared")
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                Interlocked.Increment(ref builds);
                return shared;
            })
            .SetHandlerLifetime(TimeSpan.FromSeconds(1))
            .UseForBellhopHttpJobs());
        var job = new HttpRequestJob { Url = server.Url(), ClientName = "shared" };
        await harness.RunAsync(job);

        // Held, so the factory cannot dispose the first pipeline, and with it the shared handler, while the test runs.
        var factory = harness.Services.GetRequiredService<IHttpClientFactory>();
        using var held = factory.CreateClient("shared");
        await Eventually.Async(() => Volatile.Read(ref builds) >= 2, "the pipeline is built again", () => factory.CreateClient("shared").Dispose(), TimeSpan.FromSeconds(30));
        var again = await harness.RunAsync(job);

        again.StatusCode.Should().Be(200);
        server.Requests.Should().HaveCount(2);
    }
}
