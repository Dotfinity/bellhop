using System.Net;
using System.Text;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// The response an HTTP job keeps: its body cut to the job's capture limit and marked when cut, whole at or within it;
/// the success predicate judged on the body as it arrived, up to 1 MiB; a body never read past what the job needs,
/// however long the server makes it; and the result meeting ResultSizeLimit like any other.
/// </summary>
public sealed class HttpJobResponseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestJob Job(int captureLimit = HttpRequestJob.DefaultResponseCaptureLimit, HttpSuccessPredicate? predicate = null) =>
        new() { Url = new Uri("https://api.example.com/"), ResponseCaptureLimit = captureLimit, SuccessPredicate = predicate };

    [Theory]
    [Trait("Req", "REQ-421")]
    [InlineData(10, 9, false)]
    [InlineData(10, 10, false)]
    [InlineData(10, 11, true)]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, true)]
    [InlineData(1000, 100_000, true)]
    [InlineData(HttpRequestJob.MaxResponseBodySize, HttpRequestJob.MaxResponseBodySize, false)]
    [InlineData(HttpRequestJob.MaxResponseBodySize, HttpRequestJob.MaxResponseBodySize + 1, true)]
    public async Task TheStoredBody_IsCutToTheCaptureLimit_AndMarked_AndABodyWithinItIsStoredWhole(int limit, int length, bool truncated)
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        var body = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + (i % 26))));
        harness.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.OK, body);

        var response = await harness.RunAsync(Job(limit));

        response.Body.Should().Be(body[..Math.Min(limit, length)]);
        response.BodyTruncated.Should().Be(truncated);
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [InlineData(9, "text/plain; charset=utf-8")]
    [InlineData(10, "text/plain; charset=utf-8")]
    [InlineData(11, "text/plain; charset=utf-8")]
    [InlineData(9, "application/json")]
    [InlineData(11, null)]
    public async Task ABodyCutInsideAMultiByteCharacter_IsStillNoLongerThanTheLimitInBytes(int limit, string? contentType)
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(new string('é', 50)));
            if (contentType is not null)
            {
                content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        };

        var response = await harness.RunAsync(Job(limit));

        Encoding.UTF8.GetByteCount(response.Body).Should().BeLessThanOrEqualTo(limit, $"the body {response.Body} is cut to {limit} bytes");
        response.BodyTruncated.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "TECH-114")]
    public async Task ThePredicate_IsJudgedOnTheBodyAsItArrived_NotOnTheStoredCopyCutToTheLimit()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        var body = $$"""{"padding": "{{new string('x', 5000)}}", "status": "ok"}""";
        harness.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.OK, body);

        var response = await harness.RunAsync(Job(captureLimit: 100, new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" }));

        (response.Body, response.BodyTruncated).Should().Be((body[..100], true));
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "TECH-114")]
    public async Task ABodyOver1MiB_WithAPredicate_FailsTheAttempt_AndAt1MiBIsJudged()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        var predicate = new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" };
        string Body(int bytes) => $$"""{"status": "ok", "padding": "{{new string('x', bytes - 31)}}"}""";
        Body(HttpRequestJob.MaxResponseBodySize).Length.Should().Be(HttpRequestJob.MaxResponseBodySize);
        var length = HttpRequestJob.MaxResponseBodySize;
        harness.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.OK, Body(length));

        var atTheLimit = await harness.RunAsync(Job(captureLimit: 10, predicate));
        length++;
        var context = HttpJobHarness.NewContext();
        var over = await FluentActions.Awaiting(() => harness.RunAsync(Job(captureLimit: 10, predicate), context)).Should().ThrowAsync<HttpRequestJobException>();

        atTheLimit.StatusCode.Should().Be(200);
        over.Which.Message.Should().Contain("longer than 1048576 bytes");
        var kept = context.Parameters.Get<HttpJobResponse>(HttpRequestJob.FailedResponseParameter);
        (kept.StatusCode, kept.Body, kept.BodyTruncated).Should().Be((200, """{"status":""", true));
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [InlineData(1000, null)]
    [InlineData(0, null)]
    [InlineData(1000, "$.status")]
    public async Task AnEndlessBody_IsReadNoFurtherThanTheJobNeeds(int limit, string? path)
    {
        var counting = new CountingHandler();
        await using var server = LocalHttpServer.Start(e => e.StreamAsync(50L * 1024 * 1024));
        await using var harness = HttpJobHarness.Create(
            ["127.0.0.1"],
            configure: s => s.AddHttpClient("net").UseForBellhopHttpJobs().AddHttpMessageHandler(() => counting));
        var job = new HttpRequestJob
        {
            Url = server.Url("/huge"),
            ClientName = "net",
            ResponseCaptureLimit = limit,
            SuccessPredicate = path is null ? null : new HttpSuccessPredicate { Path = path, Exists = true },
        };

        if (path is null)
        {
            var response = await harness.RunAsync(job);
            (response.Body, response.BodyTruncated).Should().Be((new string('a', limit), true));
        }
        else
        {
            await FluentActions.Awaiting(() => harness.RunAsync(job)).Should().ThrowAsync<HttpRequestJobException>().WithMessage("*longer than 1048576 bytes*");
        }

        var needed = (path is null ? limit : HttpRequestJob.MaxResponseBodySize) + 1;
        counting.BytesRead.Should().BeLessThanOrEqualTo(needed, "the worker reads one byte past what it keeps or judges, and no more");
        await Eventually.Async(() => server.BodyBytesWritten < 50L * 1024 * 1024, "the server stopped writing");
        server.BodyBytesWritten.Should().BeLessThan(16L * 1024 * 1024, "the connection was closed long before the 50 MB were sent");
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "REQ-185")]
    public async Task AResultOverTheResultSizeLimit_KeepsOnlyTheMark_WithTheWarning_AndTheJobSucceeds()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], configure: b => b.Configure(o => o.ResultSizeLimit = 200));
        node.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.OK, new string('z', 500));

        var id = await node.RunAsync(Job(), JobState.Succeeded);

        (await node.Store.GetJobResultAsync(id, Ct))!.DroppedForSize.Should().BeTrue();
        await Eventually.Async(() => node.Node.Logged("JobResultDroppedForSize").Count == 1, "the warning is logged");
        (node.Node.Logged("JobResultDroppedForSize")[0].EventId.Id, node.Node.Logged("JobResultDroppedForSize")[0].Level).Should().Be((2201, LogLevel.Warning));
        await FluentActions.Awaiting(() => node.Client.GetResultAsync<HttpJobResponse>(id, Ct)).Should().ThrowAsync<JobResultNotStoredException>();
    }

    [Fact]
    [Trait("Req", "REQ-421")]
    public async Task HeadersWithSeveralValues_AreJoined_AndABodyIsDecodedWithItsCharset()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.Latin1.GetBytes("café")) };
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=iso-8859-1");
            response.Headers.TryAddWithoutValidation("X-Many", ["one", "two"]);
            return response;
        };

        var stored = await harness.RunAsync(Job());

        (stored.Body, stored.Headers["X-Many"]).Should().Be(("café", "one, two"));
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "TECH-114")]
    [InlineData(-1)]
    [InlineData(HttpRequestJob.MaxResponseBodySize + 1)]
    public async Task ACaptureLimitOutside0To1MiB_IsRejectedWhenTheJobIsCreated_AndNothingIsStored(int limit)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);

        var failure = await FluentActions.Awaiting(() => node.EnqueueAsync(Job(limit))).Should().ThrowAsync<ArgumentException>();

        failure.Which.Message.Should().Contain("ResponseCaptureLimit");
        (await KeyHolders.AllJobsAsync(node.Store)).Should().BeEmpty();
    }

    /// <summary>Counts the response body bytes the handler's caller reads.</summary>
    private sealed class CountingHandler : DelegatingHandler
    {
        private long _read;

        public long BytesRead => Interlocked.Read(ref _read);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var inner = await response.Content.ReadAsStreamAsync(cancellationToken);
            var content = new StreamContent(new CountingStream(inner, n => Interlocked.Add(ref _read, n)));
            foreach (var (name, values) in response.Content.Headers)
            {
                content.Headers.TryAddWithoutValidation(name, values);
            }

            response.Content = content;
            return response;
        }
    }

    private sealed class CountingStream(Stream inner, Action<int> counted) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            counted(read);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            counted(read);
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
