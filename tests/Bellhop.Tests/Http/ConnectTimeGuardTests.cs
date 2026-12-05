using System.Net;
using System.Net.Sockets;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// Through a registration whose primary handler is a SocketsHttpHandler, the private-address rule is checked again when
/// the connection is made, and the connection goes only to the addresses checked: a name that resolves to a public
/// address before the request and to a private one at connect time (DNS rebinding) is refused, and dead-lettered as any
/// refusal. The application's own requests through the registration, a ConnectCallback of its own and an
/// HttpClientHandler primary handler are left as they were, so for those only the check before the request holds.
/// </summary>
/// <remarks>
/// The guard resolves through the fake resolver; the names under <c>bellhop.test</c> resolve nowhere through the machine's
/// own DNS, so a connection the guard does not make cannot reach anything by name.
/// </remarks>
public sealed class ConnectTimeGuardTests
{
    private const string _public = "93.184.216.34";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Spellings => new()
    {
        { "app.bellhop.test", "app.bellhop.test" },
        { "APP.Bellhop.Test", "app.bellhop.test" },
        { "app.bellhop.test.", "app.bellhop.test" },
        { "bücher.bellhop.test", "xn--bcher-kva.bellhop.test" },
    };

    private static Uri At(LocalHttpServer server, string host, string path = "/") => new($"http://{host}:{server.Port}{path}");

    [Theory]
    [Trait("Req", "INV-402")]
    [Trait("Req", "REQ-434")]
    [MemberData(nameof(Spellings))]
    public async Task ANameThatResolvesPublicThenPrivate_IsRefusedWhenTheConnectionIsMade_AndDeadLettered_WithoutAConnection(string host, string canonical)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var node = await HttpJobNode.StartAsync(["*.bellhop.test"], recordDefaultClient: false);
        node.Resolver.AnswerInTurn(canonical, [_public], ["127.0.0.1"]);

        var id = await node.RunAsync(new HttpRequestJob { Url = At(server, host), Timeout = TimeSpan.FromDays(1) }, JobState.DeadLettered, HttpJobNode.Patient);

        var last = node.LastTransition(id);
        (node.Job(id).Attempt, last.Reason, last.Failure!.ExceptionType)
            .Should().Be((1, JobTransitionReason.PermanentFailure, typeof(OutboundRequestRefusedException).FullName!), "a refusal at connect is no timeout or transport failure");
        last.Failure.Message.Should().Contain($"The destination host {canonical} resolves to a private-network or loopback address");
        var warning = node.Node.Logged("OutboundRequestRefused").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level, warning.Value("Rule"), warning.Value("Host"))
            .Should().Be((2240, LogLevel.Warning, (object?)OutboundRule.PrivateAddress, (object?)canonical));
        server.Connections.Should().Be(0, "nothing connected to the private address");
        node.Resolver.CallsFor(canonical).Should().Be(2, "once before the request, once when the connection was made");
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task TheConnection_GoesOnlyToTheAddressesChecked_WithoutTheHandlerResolvingTheNameItself()
    {
        // 192.0.2.1 (TEST-NET-1) is public to the rule and answers nothing.
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        await using var harness = HttpJobHarness.Create(["*.bellhop.test"], configure: s =>
            s.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }));
        harness.Resolver.Answer("app.bellhop.test", "192.0.2.1");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(1.5));

        var failure = (await FluentActions.Awaiting(() => harness.RunAsync(new HttpRequestJob { Url = At(server, "app.bellhop.test") }, ct: stop.Token))
            .Should().ThrowAsync<Exception>("the checked address cannot be reached")).Which;

        failure.Should().Match<Exception>(e => e is OperationCanceledException || e is HttpRequestException);
        Chain(failure).OfType<SocketException>().Should().NotContain(e => e.SocketErrorCode == SocketError.HostNotFound, "the name was not looked up again");
        (server.Connections, harness.Resolver.CallsFor("app.bellhop.test")).Should().Be((0, 2));
    }

    [Fact]
    [Trait("Req", "INV-402")]
    [Trait("Req", "INV-403")]
    public async Task ARedirectHopWhoseNameTurnsPrivateWhenItsConnectionIsMade_IsRefused()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var firstHop = new FirstHopRedirect("/next");
        await using var node = await HttpJobNode.StartAsync(
            ["*.bellhop.test"],
            maxRedirects: 2,
            recordDefaultClient: false,
            configure: b => b.Services.AddHttpClient(HttpRequestJob.DefaultClientName).AddHttpMessageHandler(() => firstHop));

        // Before the first hop, before the second, and when the second's connection is made.
        node.Resolver.AnswerInTurn("app.bellhop.test", [_public], [_public], ["127.0.0.1"]);

        var id = await node.RunAsync(new HttpRequestJob { Url = At(server, "app.bellhop.test", "/start"), Timeout = TimeSpan.FromDays(1) }, JobState.DeadLettered, HttpJobNode.Patient);

        (node.Job(id).Attempt, node.LastTransition(id).Failure!.ExceptionType).Should().Be((1, typeof(OutboundRequestRefusedException).FullName!));
        node.Node.Logged("OutboundRequestRefused").Should().ContainSingle().Which.Value("Rule").Should().Be(OutboundRule.PrivateAddress);
        firstHop.Paths.Should().Equal("/start", "/next");
        (server.Connections, node.Resolver.CallsFor("app.bellhop.test")).Should().Be((0, 3));
    }

    [Fact]
    [Trait("Req", "INV-402")]
    [Trait("Req", "INV-403")]
    public async Task AHandlerSharedByTwoRegistrations_GetsTheGuardOnce_AndItChecksTheJobsOfBoth()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        using var shared = new SocketsHttpHandler { AllowAutoRedirect = false };
        await using var harness = HttpJobHarness.Create(["*.bellhop.test", "127.0.0.1"], configure: s =>
        {
            s.AddHttpClient("first").ConfigurePrimaryHttpMessageHandler(() => shared).UseForBellhopHttpJobs();
            s.AddHttpClient("second").ConfigurePrimaryHttpMessageHandler(() => shared).UseForBellhopHttpJobs();
        });
        harness.Resolver.AnswerInTurn("app.bellhop.test", [_public], ["127.0.0.1"]);

        (await harness.RunAsync(new HttpRequestJob { Url = server.Url(), ClientName = "first" })).StatusCode.Should().Be(200);
        var refused = await FluentActions.Awaiting(() => harness.RunAsync(new HttpRequestJob { Url = At(server, "app.bellhop.test"), ClientName = "second" }))
            .Should().ThrowAsync<OutboundRequestRefusedException>();

        refused.Which.Rule.Should().Be(OutboundRule.PrivateAddress);
        server.Requests.Should().ContainSingle("only the first job's request arrived");
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task TheApplicationsOwnRequest_ThroughAnOptedInRegistration_IsNotChecked()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, "app"));
        await using var harness = HttpJobHarness.Create(["*.bellhop.test"], configure: s => s.AddHttpClient("app").UseForBellhopHttpJobs());
        using var client = harness.Services.GetRequiredService<IHttpClientFactory>().CreateClient("app");

        // A job's request to either host would be refused: neither is on the allowlist.
        using var byAddress = await client.GetAsync(server.Url(), Ct);
        using var byName = await client.GetAsync(server.Url(host: "localhost"), Ct);

        (byAddress.StatusCode, byName.StatusCode).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK));
        harness.Resolver.Asked.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task ARegistrationWithAConnectCallbackOfItsOwn_KeepsIt_SoOnlyTheCheckBeforeTheRequestHolds()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var connects = 0;
        var own = new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                Interlocked.Increment(ref connects);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        await using var harness = HttpJobHarness.Create(["*.bellhop.test"], configure: s =>
            s.AddHttpClient("own").ConfigurePrimaryHttpMessageHandler(() => own).UseForBellhopHttpJobs());
        harness.Resolver.AnswerInTurn("app.bellhop.test", [_public], ["127.0.0.1"]);

        var response = await harness.RunAsync(new HttpRequestJob { Url = At(server, "app.bellhop.test"), ClientName = "own" });

        response.StatusCode.Should().Be(200, "the application's callback connected, as documented");
        (connects, harness.Resolver.CallsFor("app.bellhop.test")).Should().Be((1, 1));
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task AConnectionThroughAProxy_IsMadeToTheProxy_SoOnlyTheCheckBeforeTheRequestHolds()
    {
        // The local server is the proxy: it reads the request for the destination and answers it.
        await using var proxy = LocalHttpServer.Start(e => e.RespondAsync(200, "proxied"));
        await using var harness = HttpJobHarness.Create(["*.bellhop.test"], configure: s => s
            .AddHttpClient("proxied")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { Proxy = new WebProxy(proxy.Url()), UseProxy = true })
            .UseForBellhopHttpJobs());
        harness.Resolver.AnswerInTurn("app.bellhop.test", [_public], ["127.0.0.1"]);

        var response = await harness.RunAsync(new HttpRequestJob { Url = new Uri("http://app.bellhop.test/orders"), ClientName = "proxied" });

        (response.StatusCode, response.Body).Should().Be((200, "proxied"), "the documented limit: the destination's address is the proxy's to find");
        proxy.Requests.Should().ContainSingle().Which.Target.Should().Be("http://app.bellhop.test/orders");
        harness.Resolver.CallsFor("app.bellhop.test").Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task AnHttpClientHandlerPrimary_IsCheckedOnlyBeforeTheRequest()
    {
        await using var harness = HttpJobHarness.Create(["*.bellhop.test"], configure: s =>
            s.AddHttpClient("legacy").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler()).UseForBellhopHttpJobs());
        harness.Resolver.AnswerInTurn("app.bellhop.test", [_public], ["127.0.0.1"]);

        // The handler resolves the name itself, through the machine's DNS, which knows nothing of it.
        await FluentActions.Awaiting(() => harness.RunAsync(new HttpRequestJob { Url = new Uri("http://app.bellhop.test/"), ClientName = "legacy" }))
            .Should().ThrowAsync<HttpRequestException>("the documented limit: the connection is made as the handler makes it");

        harness.Resolver.CallsFor("app.bellhop.test").Should().Be(1, "nothing checked the name again when the connection was made");
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public async Task ARegistrationOptedInWithoutAddHttpJobs_StillBuildsItsClient()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("plain").UseForBellhopHttpJobs();
        await using var provider = services.BuildServiceProvider();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("plain");
        using var response = await client.GetAsync(server.Url(), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static IEnumerable<Exception> Chain(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            yield return exception;
        }
    }

    /// <summary>Answers the first request with a redirect itself, and passes every later one on to the network.</summary>
    private sealed class FirstHopRedirect(string location) : DelegatingHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Paths)
            {
                Paths.Add(request.RequestUri!.AbsolutePath);
                if (Paths.Count == 1)
                {
                    var redirect = RecordingHttpHandler.Redirect(HttpStatusCode.Found, location);
                    redirect.RequestMessage = request;
                    return Task.FromResult(redirect);
                }
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
