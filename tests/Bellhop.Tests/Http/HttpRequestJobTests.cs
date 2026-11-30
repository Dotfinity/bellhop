using System.Net.Http.Headers;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Http;

/// <summary>
/// An HTTP job sends the request its payload describes, field by field, through the named HttpClient registration it
/// references and every handler of that registration, which alone can add credentials; a name that is not opted in
/// fails the attempt like any handler failure.
/// </summary>
public sealed class HttpRequestJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "TECH-113")]
    [Trait("Req", "REQ-421")]
    public async Task AJob_SendsOneRequestWithThePayloadsMethodUrlHeadersBodyAndContentType_AfterEveryHandlerOfItsRegistration()
    {
        var outer = new RecordingDelegatingHandler { Stamp = r => r.Headers.TryAddWithoutValidation("X-Outer", "passed") };
        var inner = new RecordingDelegatingHandler { Stamp = r => r.Headers.TryAddWithoutValidation("X-Inner", "passed") };
        await using var node = await HttpJobNode.StartAsync(
            ["api.example.com"],
            configure: b => b.Services.AddHttpClient(HttpJobNode.Recorded).AddHttpMessageHandler(() => outer).AddHttpMessageHandler(() => inner));
        var job = new HttpRequestJob
        {
            Method = "put",
            Url = new Uri("https://api.example.com/orders/42?expand=lines&x=%20y"),
            ClientName = HttpJobNode.Recorded,
            Headers = new Dictionary<string, string> { ["X-Request-Id"] = "r-42", ["Accept"] = "application/json", ["If-Match"] = "\"v1\"" },
            Body = """{"state": "shipped", "note": "é"}""",
            ContentType = "application/merge-patch+json; charset=utf-8",
            Timeout = TimeSpan.FromDays(1),
        };

        // The fake clock runs on while the request crosses the real handler pipeline, so a stalled first attempt would
        // reach its timeouts and be retried, sending the request twice.
        var id = await node.RunAsync(job, JobState.Succeeded, HttpJobNode.Patient);

        var sent = node.Transport.Requests.Should().ContainSingle().Subject;
        (sent.Method, sent.Url).Should().Be(("PUT", new Uri("https://api.example.com/orders/42?expand=lines&x=%20y")));
        (sent.Header("X-Request-Id"), sent.Header("Accept"), sent.Header("If-Match")).Should().Be(("r-42", "application/json", "\"v1\""));
        (sent.Body, sent.ContentType).Should().Be(("""{"state": "shipped", "note": "é"}""", "application/merge-patch+json; charset=utf-8"));
        (sent.Header("X-Outer"), sent.Header("X-Inner")).Should().Be(("passed", "passed"), "the request passed both handlers of the registration");
        (outer.Requests.Count, inner.Requests.Count).Should().Be((1, 1));
        (await node.Client.GetResultAsync<HttpJobResponse>(id, Ct))!.Body.Should().Be("ok");
    }

    [Fact]
    [Trait("Req", "REQ-420")]
    public async Task ABodyWithoutAContentType_IsSentAsUtf8PlainText_AndNoBodyAsNone()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);

        await harness.RunAsync(new HttpRequestJob { Method = "POST", Url = new Uri("https://api.example.com/"), Body = "naïve" });
        await harness.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/") });

        var (withBody, withoutBody) = (harness.Transport.Requests.ElementAt(0), harness.Transport.Requests.ElementAt(1));
        (withBody.Body, withBody.ContentType).Should().Be(("naïve", "text/plain; charset=utf-8"));
        (withoutBody.Method, withoutBody.Body, withoutBody.ContentType).Should().Be(("GET", null, null));
    }

    [Fact]
    [Trait("Req", "INV-404")]
    [Trait("Req", "TECH-113")]
    public async Task ARegistrationThatAddsAnAuthorizationHeader_SendsIt_ThroughAHandlerOrItsDefaultHeaders()
    {
        var stamping = new RecordingDelegatingHandler { Stamp = r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "from-the-registration") };
        await using var harness = HttpJobHarness.Create(
            ["api.example.com"],
            configure: services =>
            {
                services.AddHttpClient(HttpJobNode.Recorded).AddHttpMessageHandler(() => stamping);
                services.AddHttpClient(HttpRequestJob.DefaultClientName)
                    .ConfigureHttpClient(c => c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "ZGVmYXVsdA=="));
            });

        await harness.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/a"), ClientName = HttpJobNode.Recorded });
        await harness.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/b") });

        harness.Transport.Requests.Select(r => r.Header("Authorization")).Should().Equal("Bearer from-the-registration", "Basic ZGVmYXVsdA==");
    }

    [Theory]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "REQ-422")]
    [InlineData("not-registered", false)]
    [InlineData("registered-not-opted-in", true)]
    public async Task AClientNameThatIsNotOptedIn_FailsTheAttempt_AsAnOrdinaryFailure_AndSendsNothing(string name, bool registered)
    {
        var other = new RecordingHttpHandler();
        await using var node = await HttpJobNode.StartAsync(
            ["api.example.com"],
            configure: b =>
            {
                if (registered)
                {
                    b.Services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => other);
                }
            });

        var id = await node.RunAsync(
            new HttpRequestJob { Url = new Uri("https://api.example.com/"), ClientName = name },
            JobState.Failed,
            new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromMinutes(10)] });

        var last = node.LastTransition(id);
        (last.Reason, last.Failure!.ExceptionType).Should().Be((JobTransitionReason.Failed, typeof(InvalidOperationException).FullName!));
        last.Failure.Message.Should().Contain($"No HttpClient registration named \"{name}\"").And.Contain("UseForBellhopHttpJobs()");
        node.Job(id).RetryAt.Should().NotBeNull("the retry policy decides, as for any handler failure");
        (node.Transport.Count, other.Count).Should().Be((0, 0));
    }

    [Fact]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "TECH-114")]
    public Task OverRandomPayloads_TheRequestReceived_MatchesThePayloadFieldByField() =>
        RandomCases.ForAllAsync(150, async random =>
        {
            await using var harness = HttpJobHarness.Create(["api.example.com", "b.example.org"]);
            string[] methods = ["GET", "get", "Post", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD"];
            // Headers without a parser, so their values reach the wire as written: Microsoft.Extensions.Http's logging parses
            // known ones (User-Agent and the like), which reformats them whoever sends them.
            string[] names = ["X-Request-Id", "X-Custom", "X-Api-Key", "X-Trace", "X-Multi", "X-Empty"];
            string[] values = ["1", "a, b", "text/html; q=0.9", "\"etag\"", "", "with spaces  inside", "colon: inside", "x=1;y=2", "Bellhop/1.0 (test)"];
            string[] contentTypes = ["application/json", "text/csv; charset=utf-8", "application/x-www-form-urlencoded", "application/vnd.api+json"];
            var method = random.Pick(methods);
            var hasBody = !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) && random.Chance();
            var headers = names.Where(_ => random.Chance()).ToDictionary(n => n, _ => random.Pick(values));
            var url = new Uri($"{random.Pick(["https://api.example.com", "http://b.example.org:8080"])}/{random.Next(1000)}/{Uri.EscapeDataString(random.Pick(["a b", "ä", "x"]))}?q={random.Next()}");
            var job = new HttpRequestJob
            {
                Method = method,
                Url = url,
                ClientName = random.Chance() ? HttpJobNode.Recorded : HttpRequestJob.DefaultClientName,
                Headers = headers,
                Body = hasBody ? $"{{\"n\": {random.Next()}, \"s\": \"{new string((char)random.Next('a', 'z' + 1), random.Next(0, 50))}\"}}" : null,
                ContentType = hasBody && random.Chance() ? random.Pick(contentTypes) : null,
            };

            await harness.RunAsync(job);

            var sent = harness.Transport.Requests.Should().ContainSingle().Subject;
            (sent.Method, sent.Url).Should().Be((method.ToUpperInvariant(), url));
            foreach (var (name, value) in headers)
            {
                sent.Header(name).Should().Be(value, name);
            }

            sent.Headers.Keys.Except(headers.Keys, StringComparer.OrdinalIgnoreCase).Should().BeSubsetOf(["Content-Type", "Content-Length"], "nothing else is added");
            sent.Body.Should().Be(job.Body);
            sent.ContentType.Should().Be(job.Body is null ? null : job.ContentType ?? "text/plain; charset=utf-8");
        });
}
