using System.Net;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Http;

/// <summary>
/// An HTTP job's request timeout: measured on the node's clock over the whole exchange, the body included; when it
/// passes, the request is cancelled and the attempt fails with a TimeoutException and no stored response, so the retry
/// policy decides; the HttpClient's own timeout plays no part; and a cancellation of the job is not reported as a timeout.
/// </summary>
public sealed class HttpJobTimeoutTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestJob Slow(TimeSpan? timeout = null) => new() { Url = new Uri("https://api.example.com/slow"), Timeout = timeout ?? _timeout };

    [Fact]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "REQ-422")]
    public async Task ARequestSlowerThanTheJobsTimeout_IsCancelledOnceTheTimeoutHasPassedOnTheClock_AndFailsWithATimeoutException()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        var cancelled = new TaskCompletionSource();
        harness.Transport.RespondAsync = async (_, _, ct) =>
        {
            await using var _ = ct.Register(() => cancelled.TrySetResult());
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
            return RecordingHttpHandler.Answer(HttpStatusCode.OK);
        };

        var run = harness.RunAsync(Slow());
        await Eventually.Async(() => harness.Transport.Count == 1, "the request was sent");
        harness.Clock.Advance(_timeout - TimeSpan.FromMilliseconds(1));
        await Task.Delay(100, Ct);

        run.IsCompleted.Should().BeFalse("the timeout has not passed yet");
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var failure = await FluentActions.Awaiting(() => run).Should().ThrowAsync<TimeoutException>();
        failure.Which.Message.Should().Contain("did not complete within its timeout of");
        cancelled.Task.IsCompleted.Should().BeTrue("the request was cancelled");
    }

    [Fact]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "REQ-422")]
    public async Task TheTimeout_AlsoCoversReadingTheBody()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) };

        var run = harness.RunAsync(Slow());
        await Eventually.Async(() => harness.Transport.Count == 1, "the request was sent");
        await Task.Delay(50, Ct);
        run.IsCompleted.Should().BeFalse("the body is still arriving");
        harness.Clock.Advance(_timeout);

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    [Trait("Req", "REQ-420")]
    public async Task TheHttpClientsOwnTimeout_IsNotUsed_SoItCannotCutALongerJobTimeoutShort()
    {
        await using var harness = HttpJobHarness.Create(
            ["api.example.com"],
            configure: s => s.AddHttpClient(HttpJobNode.Recorded).ConfigureHttpClient(c => c.Timeout = TimeSpan.FromMilliseconds(50)));
        harness.Transport.RespondAsync = async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
            return RecordingHttpHandler.Answer(HttpStatusCode.OK, "late but in time");
        };

        var response = await harness.RunAsync(new HttpRequestJob { Url = new Uri("https://api.example.com/"), ClientName = HttpJobNode.Recorded, Timeout = TimeSpan.FromDays(1) });

        response.Body.Should().Be("late but in time");
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task ACancellationOfTheAttempt_IsNotReportedAsATimeout()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        harness.Transport.RespondAsync = async (_, _, ct) =>
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
            return RecordingHttpHandler.Answer(HttpStatusCode.OK);
        };
        using var attempt = new CancellationTokenSource();

        var run = harness.RunAsync(Slow(), ct: attempt.Token);
        await Eventually.Async(() => harness.Transport.Count == 1, "the request was sent");
        await attempt.CancelAsync();

        var failure = await FluentActions.Awaiting(() => run).Should().ThrowAsync<Exception>();
        failure.Which.Should().BeAssignableTo<OperationCanceledException>().And.NotBeOfType<TimeoutException>();
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "SCN-402")]
    public async Task AServerThatDoesNotAnswerWithinTheTimeout_FailsTheAttempt_StoresNoResponse_AndARetryIsScheduled()
    {
        await using var server = LocalHttpServer.Start(e => e.HoldAsync());
        await using var node = await HttpJobNode.StartAsync(["127.0.0.1"], recordDefaultClient: false);

        var id = await node.EnqueueAsync(
            new HttpRequestJob { Url = server.Url("/never"), Timeout = _timeout },
            new EnqueueOptions { Timeout = TimeSpan.FromDays(30), MaxAttempts = 3, RetryDelays = [TimeSpan.FromHours(1)] });
        await node.RunUntilAsync(id, JobState.Processing);

        // The clock stands still until the request has arrived, so its timeout cannot pass on the way.
        await Eventually.Async(() => server.Requests.Count == 1, "the request reached the server");
        node.Job(id).State.Should().Be(JobState.Processing);
        await node.RunUntilAsync(() => node.Job(id).State == JobState.Failed, "the request timed out");

        var last = node.LastTransition(id);
        (last.Reason, last.Failure!.ExceptionType).Should().Be((JobTransitionReason.Failed, typeof(TimeoutException).FullName!));
        node.Job(id).RetryAt.Should().NotBeNull();
        node.FailedResponse(id).Should().BeNull("no response arrived");
        server.Requests.Should().ContainSingle();
        await Eventually.Async(() => server.ClosedByClient == 1, "the client gave the request up");
    }

    [Fact]
    [Trait("Req", "REQ-422")]
    public async Task AJobCancelledWhileItsRequestWaits_IsCancelled_NotFailedAsATimeout()
    {
        await using var server = LocalHttpServer.Start(e => e.HoldAsync());
        await using var node = await HttpJobNode.StartAsync(["127.0.0.1"], recordDefaultClient: false);
        var id = await node.EnqueueAsync(new HttpRequestJob { Url = server.Url("/never"), Timeout = TimeSpan.FromDays(1) }, HttpJobNode.Patient);
        await node.Node.RunUntilAsync(() => server.Requests.Count == 1, "the request reached the server");

        await node.Client.CancelAsync(id, Ct);
        // The clock moves while the request waits, so the node's cancellation watch comes round.
        await node.RunUntilAsync(() => node.Job(id).State == JobState.Cancelled, "the run was cancelled");

        node.Store.History(id).Should().NotContain(t => t.Failure != null && t.Failure.ExceptionType == typeof(TimeoutException).FullName);
        node.LastTransition(id).Reason.Should().NotBe(JobTransitionReason.Timeout);
    }

    /// <summary>A body that never delivers a byte until its read is cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
