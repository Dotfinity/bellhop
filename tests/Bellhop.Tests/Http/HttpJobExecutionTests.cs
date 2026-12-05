using System.Net.Sockets;
using System.Text;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Http;

/// <summary>
/// HTTP jobs on a worker on the in-memory store, against a local server: an accepted response succeeds the job with the
/// response as its result; any other response fails the attempt, so the retry policy decides between Failed and
/// DeadLettered, and is kept with the job; a refused connection, a name that does not resolve or a failed TLS
/// handshake fails it with nothing kept.
/// </summary>
public sealed class HttpJobExecutionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly EnqueueOptions _fiveAttempts = new() { Timeout = TimeSpan.FromDays(30), MaxAttempts = 5, RetryDelays = [TimeSpan.FromSeconds(1)] };

    private static readonly EnqueueOptions _twoAttempts = new() { Timeout = TimeSpan.FromDays(30), MaxAttempts = 2, RetryDelays = [TimeSpan.FromHours(1)] };

    private static Task<HttpJobNode> StartAsync(Action<BellhopBuilder>? configure = null) =>
        HttpJobNode.StartAsync(["127.0.0.1", "localhost"], recordDefaultClient: false, configure: configure);

    /// <summary>A job for the server, with a timeout no run reaches while the fake clock runs on during real I/O.</summary>
    private static HttpRequestJob For(LocalHttpServer server, string path = "/", IReadOnlyList<int>? accepted = null, HttpSuccessPredicate? predicate = null) =>
        new() { Url = server.Url(path), AcceptedStatusCodes = accepted ?? [], SuccessPredicate = predicate, Timeout = TimeSpan.FromDays(1) };

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "REQ-420")]
    public async Task A200_SucceedsTheJob_AndItsStatusHeadersAndBody_AreTheResultReadByJobId()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, """{"status": "ok"}""", ("Content-Type", "application/json"), ("X-Served-By", "local")));
        await using var node = await StartAsync();

        var id = await node.RunAsync(For(server, "/orders?id=7"), JobState.Succeeded, _fiveAttempts);

        var result = (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!;
        (result.StatusCode, result.Body, result.BodyTruncated).Should().Be((200, """{"status": "ok"}""", false));
        (result.Headers["X-Served-By"], result.Headers["Content-Type"]).Should().Be(("local", "application/json"));
        server.Requests.Should().ContainSingle().Which.Target.Should().Be("/orders?id=7");
        node.FailedResponse(id).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "TECH-114")]
    [InlineData("equals")]
    [InlineData("exists")]
    public async Task APredicateThatHoldsForTheBody_SucceedsTheJob(string kind)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, """{"status": "ok", "id": 9}"""));
        await using var node = await StartAsync();
        var predicate = kind == "equals" ? new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" } : new HttpSuccessPredicate { Path = "$.id", Exists = true };

        var id = await node.RunAsync(For(server, predicate: predicate), JobState.Succeeded, _fiveAttempts);

        (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!.StatusCode.Should().Be(200);
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "REQ-416")]
    public async Task ARedirectTheJobAccepts_IsNotFollowed_AndSucceedsTheJob()
    {
        await using var server = LocalHttpServer.Start(e => e.Request.Target == "/start" ? e.RedirectAsync(302, "/next") : e.RespondAsync(200));
        await using var node = await StartAsync();

        var id = await node.RunAsync(For(server, "/start", accepted: [200, 302]), JobState.Succeeded, _fiveAttempts);

        (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!.StatusCode.Should().Be(302);
        server.Requests.Select(r => r.Target).Should().Equal("/start");
    }

    [Fact]
    [Trait("Req", "SCN-402")]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "REQ-420")]
    public async Task Scn402_A503ToAJobAccepting200And204_FailsTheAttempt_SchedulesARetry_AndKeepsThe503()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(503, $"busy {e.Number + 1}", ("Retry-After", "120")));
        await using var node = await StartAsync();
        var id = await node.EnqueueAsync(For(server, "/sync", accepted: [200, 204]), new EnqueueOptions { Timeout = TimeSpan.FromDays(30), MaxAttempts = 5, RetryDelays = [TimeSpan.FromMinutes(10)] });

        await node.RunUntilAsync(id, JobState.Failed);

        var job = node.Job(id);
        job.Attempt.Should().Be(1);
        job.RetryAt.Should().BeCloseTo(node.LastTransition(id).At.AddMinutes(10), TimeSpan.FromMinutes(2), "the retry is scheduled by the backoff, with its jitter");
        var last = node.LastTransition(id);
        (last.Reason, last.Failure!.ExceptionType).Should().Be((JobTransitionReason.Failed, typeof(HttpRequestJobException).FullName!));
        last.Failure.Message.Should().Contain("503").And.Contain("200, 204").And.NotContain("busy");
        var kept = node.FailedResponse(id)!;
        (kept.StatusCode, kept.Body, kept.Headers["Retry-After"]).Should().Be((503, "busy 1", "120"));
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "SCN-402")]
    public async Task TheSame503AtTheFifthAttempt_DeadLettersTheJob_KeepingTheLastResponse_WhichReplacedEachEarlierOne()
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(503, $"busy {e.Number + 1}"));
        await using var node = await StartAsync();

        var id = await node.RunAsync(For(server, accepted: [200, 204]), JobState.DeadLettered, _fiveAttempts);

        (node.Job(id).Attempt, node.LastTransition(id).Reason).Should().Be((5, JobTransitionReason.AttemptsExhausted));
        node.FailedResponse(id)!.Body.Should().Be("busy 5", "a later failed attempt's response replaces the earlier one");
        server.Requests.Should().HaveCount(5);
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "REQ-421")]
    public async Task AFailedAttemptsResponse_StaysWithTheJob_WhenALaterAttemptSucceeds()
    {
        await using var server = LocalHttpServer.Start(e => e.Number == 0 ? e.RespondAsync(500, "broken") : e.RespondAsync(200, "fine"));
        await using var node = await StartAsync();

        var id = await node.RunAsync(For(server), JobState.Succeeded, _fiveAttempts);

        (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!.Body.Should().Be("fine");
        node.FailedResponse(id)!.Body.Should().Be("broken", "the success leaves the failed attempt's response, as documented");
    }

    [Theory]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "TECH-114")]
    [InlineData("""{"status": "error"}""")]
    [InlineData("""{"state": "ok"}""")]
    [InlineData("<html>ok</html>")]
    [InlineData("")]
    public async Task A200WhoseBodyDoesNotSatisfyThePredicate_OrIsNotJson_FailsTheAttempt_AndIsKept(string body)
    {
        await using var server = LocalHttpServer.Start(e => e.RespondAsync(200, body));
        await using var node = await StartAsync();

        var id = await node.RunAsync(For(server, predicate: new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" }), JobState.Failed, _twoAttempts);

        node.LastTransition(id).Failure!.Message.Should().Be("The response body does not satisfy the job's success predicate.");
        (node.FailedResponse(id)!.StatusCode, node.FailedResponse(id)!.Body).Should().Be((200, body));
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "REQ-416")]
    public async Task ARedirectTheJobDoesNotAccept_WithMaxRedirectsZero_FailsTheAttempt_AndTheRedirectIsKept()
    {
        await using var server = LocalHttpServer.Start(e => e.RedirectAsync(307, "/elsewhere"));
        await using var node = await StartAsync();

        var id = await node.RunAsync(For(server), JobState.Failed, _twoAttempts);

        var kept = node.FailedResponse(id)!;
        (kept.StatusCode, kept.Headers["Location"]).Should().Be((307, "/elsewhere"));
        server.Requests.Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task ARefusedConnection_FailsTheAttempt_WithNothingKept()
    {
        await using var node = await StartAsync();
        using var closed = ClosedPort.Reserve();
        var url = new Uri($"http://127.0.0.1:{closed.Port}/");

        var id = await node.RunAsync(new HttpRequestJob { Url = url, Timeout = TimeSpan.FromDays(1) }, JobState.Failed, _twoAttempts);

        AssertTransportFailure(node, id);
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task AFailedTlsHandshake_FailsTheAttempt_WithNothingKept()
    {
        await using var server = LocalHttpServer.StartRaw(async (stream, ct) =>
        {
            // Plain HTTP where the client expects a TLS server hello.
            _ = await stream.ReadAsync(new byte[512], ct);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), ct);
        });
        await using var node = await StartAsync();

        var id = await node.RunAsync(new HttpRequestJob { Url = server.Url(scheme: "https"), Timeout = TimeSpan.FromDays(1) }, JobState.Failed, _twoAttempts);

        AssertTransportFailure(node, id);
        node.LastTransition(id).Failure!.Message.Should().Contain("SSL connection could not be established", "the handshake is what failed");
        server.Connections.Should().BeGreaterThan(0);
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task AHostNameThatDoesNotResolve_WhenTheConnectionIsMade_FailsTheAttempt_WithNothingKept()
    {
        // The name is an entry, so Bellhop does not resolve it: the transport does, and here it finds nothing.
        await using var node = await HttpJobNode.StartAsync(
            ["no-such-host.example"],
            recordDefaultClient: false,
            configure: b => b.Services.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = (_, _) => throw new SocketException((int)SocketError.HostNotFound),
            }));

        var id = await node.RunAsync(new HttpRequestJob { Url = new Uri("https://no-such-host.example/"), Timeout = TimeSpan.FromDays(1) }, JobState.Failed, _twoAttempts);

        AssertTransportFailure(node, id);
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "INV-402")]
    public async Task AWildcardCoveredNameThatDoesNotResolve_FailsTheAttempt_WithARetry_NotADeadLetter()
    {
        await using var node = await HttpJobNode.StartAsync(["*.example.com"]);
        node.Resolver.Fail("api.example.com");

        var id = await node.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/") }, JobState.Failed, _twoAttempts);

        AssertTransportFailure(node, id);
        node.LastTransition(id).Failure!.Message.Should().Contain("could not be resolved");
        node.Transport.Count.Should().Be(0);
    }

    private static void AssertTransportFailure(HttpJobNode node, JobId id)
    {
        var last = node.LastTransition(id);
        (last.Reason, last.Failure!.ExceptionType).Should().Be((JobTransitionReason.Failed, typeof(HttpRequestException).FullName!));
        node.Job(id).RetryAt.Should().NotBeNull("the retry policy decides");
        node.FailedResponse(id).Should().BeNull("no response arrived");
    }
}
