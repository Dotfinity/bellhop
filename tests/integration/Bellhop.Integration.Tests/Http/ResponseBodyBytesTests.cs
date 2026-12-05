using System.Net;
using System.Text;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Http;

/// <summary>
/// The stored body's UTF-8 form stays within the job's capture limit, however much decoding grows it (an undecodable
/// byte becomes a three-byte U+FFFD, a Latin-1 letter a two-byte one), without splitting a surrogate pair; and a failed
/// attempt's kept response too large for ResultSizeLimit is kept without its body. A later attempt that gets no response
/// leaves the earlier response in place.
/// </summary>
public sealed class ResponseBodyBytesTests
{
    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static HttpRequestJob Job(int captureLimit) => new() { Url = new Uri("https://api.example.com/"), ResponseCaptureLimit = captureLimit };

    private static HttpResponseMessage Bytes(byte[] body, string? contentType = null)
    {
        var content = new ByteArrayContent(body);
        if (contentType is not null)
        {
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [InlineData(10, 5, true)]
    [InlineData(10, 10, true)]
    [InlineData(10, 11, true)]
    [InlineData(9, 3, false)]
    [InlineData(3, 1, false)]
    [InlineData(2, 1, true)]
    [InlineData(0, 1, true)]
    public async Task ABodyOfUndecodableBytes_IsStoredWithinTheLimitInUtf8Bytes(int limit, int length, bool truncated)
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) => Bytes([.. Enumerable.Repeat((byte)0xFF, length)]);

        var response = await harness.RunAsync(Job(limit));

        _strictUtf8.GetByteCount(response.Body).Should().BeLessThanOrEqualTo(limit);
        response.Body.Should().Be(new string('\uFFFD', Math.Min(length, limit / 3)), "the longest start that fits is kept");
        response.BodyTruncated.Should().Be(truncated);
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [InlineData(10, 20, 5)]
    [InlineData(30, 20, 15)]
    [InlineData(40, 20, 20)]
    public async Task ALatin1Body_IsStoredWithinTheLimitInUtf8Bytes(int limit, int letters, int kept)
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) => Bytes(Encoding.Latin1.GetBytes(new string('é', letters)), "text/plain; charset=iso-8859-1");

        var response = await harness.RunAsync(Job(limit));

        response.Body.Should().Be(new string('é', kept));
        response.BodyTruncated.Should().Be(kept < letters);
    }

    [Theory]
    [Trait("Req", "REQ-421")]
    [InlineData(6, "\uFFFD", true)]
    [InlineData(7, "\uFFFD\U0001F600", false)]
    [InlineData(8, "\uFFFD\U0001F600", false)]
    public async Task ACharacterOutsideTheBasicPlane_AtTheLimit_IsKeptWholeOrLeftOut_NeverSplit(int limit, string body, bool truncated)
    {
        // Five bytes arrive; they decode to seven in UTF-8.
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) => Bytes([0xFF, .. Encoding.UTF8.GetBytes("\U0001F600")]);

        var response = await harness.RunAsync(Job(limit));

        (response.Body, response.BodyTruncated).Should().Be((body, truncated));
        _strictUtf8.GetByteCount(response.Body).Should().BeLessThanOrEqualTo(limit, "no lone surrogate is stored");
    }

    [Theory]
    [Trait("Req", "REQ-422")]
    [InlineData(500, "", true)]
    [InlineData(20, "zzzzzzzzzzzzzzzzzzzz", false)]
    public async Task AFailedResponseTooLargeForTheResultSizeLimit_IsKeptWithItsHeadersAndWithoutItsBody(int length, string kept, bool truncated)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], configure: b => b.Configure(o => o.ResultSizeLimit = 300));
        node.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.ServiceUnavailable, new string('z', length), ("X-Served-By", "local"));

        var id = await node.RunAsync(Job(HttpRequestJob.DefaultResponseCaptureLimit), JobState.Failed, new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromHours(1)] });

        var response = node.FailedResponse(id)!;
        (response.StatusCode, response.Body, response.BodyTruncated, response.Headers["X-Served-By"]).Should().Be((503, kept, truncated, "local"));
        node.Job(id).Parameters[HttpRequestJob.FailedResponseParameter].Length.Should().BeLessThanOrEqualTo(300);
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task AnAttemptThatTimesOutAfterOneThatGotA503_LeavesThe503AsTheKeptResponse()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        node.Transport.RespondAsync = async (_, n, ct) =>
        {
            if (n == 0)
            {
                return RecordingHttpHandler.Answer(HttpStatusCode.ServiceUnavailable, "busy");
            }

            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("The request was not cancelled.");
        };
        var id = await node.EnqueueAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/") }, new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] });

        // The clock stands still while an attempt runs, so the first gets its 503, and the second's request arrives
        // before the clock moves on to its timeout.
        await node.RunUntilAsync([id], () => node.Transport.Count == 2, "the second attempt's request was sent");
        await node.RunUntilAsync(() => node.Job(id) is { Attempt: 2, State: JobState.Failed }, "the second attempt timed out");

        node.LastTransition(id).Failure!.ExceptionType.Should().Be(typeof(TimeoutException).FullName);
        (node.FailedResponse(id)!.StatusCode, node.FailedResponse(id)!.Body).Should().Be((503, "busy"), "as documented: an attempt without a response replaces nothing");
    }
}
