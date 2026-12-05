using System.Net;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// The value of a header an HTTP job marks sensitive appears in no log line written while the job is enqueued, run,
/// retried and dead-lettered, Microsoft.Extensions.Http's own request logging at Trace included; and the stored response,
/// as a result or a failed attempt's, masks the response headers the job marks and always Set-Cookie. The value is one
/// of the suite's canary secrets, so the secret scan of every test host's log looks for it too.
/// </summary>
public sealed class HttpJobSensitiveHeaderTests
{
    private const string _canary = SecretScan.CanaryHeaderValue;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestJob Marked(string clientName = HttpJobNode.Recorded) => new()
    {
        Url = new Uri("https://api.example.com/hooks?id=1"),
        ClientName = clientName,
        Headers = new Dictionary<string, string> { ["X-Api-Key"] = _canary, ["X-Trace"] = "visible-trace" },
        SensitiveHeaders = ["x-api-key", "X-Session"],
    };

    private static HttpResponseMessage Answer(HttpStatusCode status) => RecordingHttpHandler.Answer(
        status, "the body", ("X-Session", _canary), ("Set-Cookie", $"sid={_canary}; HttpOnly"), ("X-Served-By", "visible-id"));

    [Fact]
    [Trait("Req", "INV-405")]
    [Trait("Req", "NFR-41")]
    public async Task ASensitiveHeadersValue_AppearsInNoLogLine_WhileTheJobIsEnqueuedRunRetriedAndDeadLettered()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        node.Transport.Respond = (_, _) => Answer(HttpStatusCode.ServiceUnavailable);

        var id = await node.RunAsync(Marked(), JobState.DeadLettered, new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] });
        // The dead letter is logged after its write commits, so the store shows it before the log does.
        await node.RunUntilAsync(() => node.Node.Logged("JobDeadLettered").Count > 0, "the dead letter was logged");

        node.Transport.Requests.Should().HaveCount(3).And.OnlyContain(r => r.Header("X-Api-Key") == _canary, "the request itself carries the value");
        var entries = node.Node.Logs.Entries.ToList();
        var client = entries.Where(e => e.Category.StartsWith("System.Net.Http.HttpClient.rec.", StringComparison.Ordinal)).ToList();
        client.Should().Contain(e => e.Level == LogLevel.Trace, "Microsoft.Extensions.Http logged the request's headers at Trace");
        client.Should().Contain(e => e.Message.Contains("X-Api-Key: *", StringComparison.OrdinalIgnoreCase), "the header is logged by name, its value redacted");
        node.Node.Logged("JobDeadLettered").Should().ContainSingle();
        entries.Should().NotContain(e => Leaks(e), "no log line holds the sensitive value");
        node.Job(id).Attempt.Should().Be(3);
    }

    [Fact]
    [Trait("Req", "INV-405")]
    public async Task ARegistrationThatTurnedRedactionOffBeforeOptingIn_StillLogsNoHeaderValue()
    {
        var transport = new RecordingHttpHandler();
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], transport: transport, configure: b => b.Services
            .AddHttpClient("unredacted")
            .ConfigurePrimaryHttpMessageHandler(() => transport)
            .RedactLoggedHeaders(_ => false)
            .UseForBellhopHttpJobs()
            .AddDefaultLogger());

        await node.RunAsync(Marked("unredacted"), JobState.Succeeded);

        transport.Requests.Should().ContainSingle().Which.Header("X-Api-Key").Should().Be(_canary);
        var client = node.Node.Logs.Entries.Where(e => e.Category.StartsWith("System.Net.Http.HttpClient.unredacted.", StringComparison.Ordinal)).ToList();
        client.Should().Contain(e => e.Level == LogLevel.Trace && e.Message.Contains("X-Trace: *", StringComparison.Ordinal), "the opt-in's redaction, of every header, wins");
        node.Node.Logs.Entries.Should().NotContain(e => Leaks(e));
    }

    [Fact]
    [Trait("Req", "INV-405")]
    public async Task TheResultsResponseHeaders_AreMasked_WhenTheJobMarksThem_AndSetCookieAlways()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        node.Transport.Respond = (_, _) => Answer(HttpStatusCode.OK);

        var id = await node.RunAsync(Marked(), JobState.Succeeded);

        var result = (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!;
        (result.Headers["X-Session"], result.Headers["Set-Cookie"], result.Headers["X-Served-By"]).Should().Be(("***", "***", "visible-id"));
        (await node.Store.GetJobResultAsync(id, Ct))!.Json.Should().NotContain(_canary);
    }

    [Fact]
    [Trait("Req", "INV-405")]
    [Trait("Req", "REQ-422")]
    public async Task AFailedAttemptsKeptResponse_MasksTheSameHeaders()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        node.Transport.Respond = (_, _) => Answer(HttpStatusCode.BadGateway);

        var id = await node.RunAsync(Marked(), JobState.Failed, new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromHours(1)] });

        var kept = node.FailedResponse(id)!;
        (kept.StatusCode, kept.Headers["X-Session"], kept.Headers["Set-Cookie"], kept.Headers["X-Served-By"]).Should().Be((502, "***", "***", "visible-id"));
        node.Job(id).Parameters.Values.Should().NotContain(v => v.Contains(_canary, StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "INV-405")]
    [InlineData("set-cookie")]
    [InlineData("SET-COOKIE")]
    [InlineData("x-session")]
    public async Task AResponseHeaderName_IsMaskedInAnyLetterCase(string name)
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.OK, "", (name, _canary));

        var response = await harness.RunAsync(Marked());

        response.Headers.Should().ContainKey(name).WhoseValue.Should().Be("***");
    }

    private static bool Leaks(LogEntry entry) =>
        entry.Message.Contains(_canary, StringComparison.Ordinal)
        || (entry.Exception?.ToString().Contains(_canary, StringComparison.Ordinal) ?? false)
        || (entry.State?.Values.Any(v => v?.ToString()?.Contains(_canary, StringComparison.Ordinal) ?? false) ?? false);
}
