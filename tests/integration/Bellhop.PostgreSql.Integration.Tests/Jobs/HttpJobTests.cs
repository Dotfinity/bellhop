using System.Text;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// HTTP jobs on a worker on PostgreSQL, against a local server: an accepted response is the job's result, read by job
/// id; any other response fails the attempt, so the retry policy decides between Failed and DeadLettered, and is kept
/// with the job, a later attempt's replacing it; a timeout, a refused connection or a failed TLS handshake keeps nothing;
/// and a refused destination is dead-lettered on its first attempt without a request.
/// </summary>
public sealed class HttpJobTests(PostgresServer server)
{
    private static readonly EnqueueOptions _twoAttempts = new() { Timeout = TimeSpan.FromDays(30), MaxAttempts = 2, RetryDelays = [TimeSpan.FromHours(1)] };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestJob For(LocalHttpServer local, string path = "/", IReadOnlyList<int>? accepted = null, HttpSuccessPredicate? predicate = null) =>
        new() { Url = local.Url(path), AcceptedStatusCodes = accepted ?? [], SuccessPredicate = predicate, Timeout = TimeSpan.FromDays(1) };

    private async Task<(TestDatabase Db, IAsyncDisposable Store, HttpJobNode Node)> StartAsync(IReadOnlyList<string>? allowlist = null)
    {
        var db = await server.CreateDatabaseAsync();
        var store = await db.CreateMigratedStoreAsync();
        var node = await HttpJobNode.StartAsync(allowlist ?? ["127.0.0.1"], store: store, clock: await db.NowAsync(), recordDefaultClient: false);
        return (db, store, node);
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "REQ-420")]
    public async Task A200_SucceedsTheJob_AndItsStatusHeadersAndBody_AreTheResultReadByJobId()
    {
        await using var local = LocalHttpServer.Start(e => e.RespondAsync(200, """{"status": "ok"}""", ("X-Served-By", "local")));
        var (db, store, node) = await StartAsync();
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;

        var id = await node.RunAsync(For(local, "/ping", predicate: new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" }), JobState.Succeeded, _twoAttempts);

        var result = (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!;
        (result.StatusCode, result.Body, result.Headers["X-Served-By"]).Should().Be((200, """{"status": "ok"}""", "local"));
        local.Requests.Should().ContainSingle().Which.Target.Should().Be("/ping");
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "REQ-416")]
    public async Task ARedirectTheJobAccepts_IsNotFollowed_AndSucceedsTheJob()
    {
        await using var local = LocalHttpServer.Start(e => e.RedirectAsync(302, "/next"));
        var (db, store, node) = await StartAsync();
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;

        var id = await node.RunAsync(For(local, "/start", accepted: [302]), JobState.Succeeded, _twoAttempts);

        (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!.StatusCode.Should().Be(302);
        local.Requests.Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "SCN-402")]
    [Trait("Req", "REQ-422")]
    public async Task Scn402_A503ToAJobAccepting200And204_IsFailedWithARetryAndThe503Kept_AndAtItsLastAttemptDeadLettered_KeepingTheLaterResponse()
    {
        await using var local = LocalHttpServer.Start(e => e.RespondAsync(503, $"busy {e.Number + 1}", ("Retry-After", "60")));
        var (db, store, node) = await StartAsync();
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;

        var id = await node.RunAsync(For(local, accepted: [200, 204]), JobState.Failed, _twoAttempts);

        node.Job(id).RetryAt.Should().NotBeNull();
        node.LastTransition(id).Failure!.ExceptionType.Should().Be(typeof(HttpRequestJobException).FullName);
        (node.FailedResponse(id)!.StatusCode, node.FailedResponse(id)!.Body, node.FailedResponse(id)!.Headers["Retry-After"]).Should().Be((503, "busy 1", "60"));

        await db.MoveBackAsync(id, "retry_at", 2 * 3600);
        await node.RunUntilAsync(id, JobState.DeadLettered);

        (node.Job(id).Attempt, node.LastTransition(id).Reason).Should().Be((2, JobTransitionReason.AttemptsExhausted));
        node.FailedResponse(id)!.Body.Should().Be("busy 2", "the later attempt's response replaced the earlier one");
    }

    [Theory]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "TECH-114")]
    [InlineData("""{"status": "error"}""")]
    [InlineData("not json")]
    public async Task A200ThatFailsThePredicate_OrIsNotJson_FailsTheAttempt_AndIsKept(string body)
    {
        await using var local = LocalHttpServer.Start(e => e.RespondAsync(200, body));
        var (db, store, node) = await StartAsync();
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;

        var id = await node.RunAsync(For(local, predicate: new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" }), JobState.Failed, _twoAttempts);

        (node.FailedResponse(id)!.StatusCode, node.FailedResponse(id)!.Body).Should().Be((200, body));
    }

    [Theory]
    [Trait("Req", "REQ-422")]
    [InlineData("refused connection")]
    [InlineData("failed TLS handshake")]
    public async Task ATransportFailure_FailsTheAttempt_WithNothingKept(string failure)
    {
        await using var tls = LocalHttpServer.StartRaw(async (stream, ct) =>
        {
            _ = await stream.ReadAsync(new byte[512], ct);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
        });
        var (db, store, node) = await StartAsync();
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;
        using var closed = ClosedPort.Reserve();
        var url = failure == "refused connection" ? new Uri($"http://127.0.0.1:{closed.Port}/") : tls.Url(scheme: "https");

        var id = await node.RunAsync(new HttpRequestJob { Url = url, Timeout = TimeSpan.FromDays(1) }, JobState.Failed, _twoAttempts);

        node.LastTransition(id).Failure!.ExceptionType.Should().Be(typeof(HttpRequestException).FullName);
        node.FailedResponse(id).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task AServerThatDoesNotAnswerWithinTheTimeout_FailsTheAttemptWithATimeout_WithNothingKept()
    {
        await using var local = LocalHttpServer.Start(e => e.HoldAsync());
        var (db, store, node) = await StartAsync();
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;

        var id = await node.EnqueueAsync(new HttpRequestJob { Url = local.Url("/never"), Timeout = TimeSpan.FromSeconds(10) }, _twoAttempts);
        await node.RunUntilAsync(id, JobState.Processing);

        // The clock stands still until the request has arrived, so its timeout cannot pass on the way.
        await Eventually.Async(() => local.Requests.Count == 1, "the request reached the server");
        await node.RunUntilAsync(() => node.Job(id).State == JobState.Failed, "the request timed out");

        node.LastTransition(id).Failure!.ExceptionType.Should().Be(typeof(TimeoutException).FullName);
        node.FailedResponse(id).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-401")]
    public async Task AHostOffTheAllowlist_IsDeadLetteredOnItsFirstAttempt_WithoutARequest_NamingTheAllowlistRule()
    {
        await using var local = LocalHttpServer.Start(e => e.RespondAsync(200));
        var (db, store, node) = await StartAsync(["localhost"]);
        await using var database = db;
        await using var storeScope = store;
        await using var nodeScope = node;

        var id = await node.RunAsync(For(local), JobState.DeadLettered, _twoAttempts);

        var last = node.LastTransition(id);
        (node.Job(id).Attempt, last.Reason, last.Failure!.ExceptionType).Should().Be((1, JobTransitionReason.PermanentFailure, typeof(OutboundRequestRefusedException).FullName!));
        last.Failure.Message.Should().Contain("not on the destination allowlist");
        local.Requests.Should().BeEmpty();
        local.Connections.Should().Be(0);
    }
}
