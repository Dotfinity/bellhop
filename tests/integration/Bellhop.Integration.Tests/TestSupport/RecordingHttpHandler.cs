using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A primary handler that sends nothing: it records every request that reaches it and answers with what the test
/// scripts, 200 with the body "ok" by default.
/// </summary>
public sealed class RecordingHttpHandler : HttpMessageHandler
{
    /// <summary>The requests, in the order they arrived.</summary>
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>The answer to the request and how many came before it; 200 "ok" when null.</summary>
    public Func<RecordedRequest, int, HttpResponseMessage>? Respond { get; set; }

    /// <summary>An answer that takes its time, given the request's token; used instead of <see cref="Respond"/> when set.</summary>
    public Func<RecordedRequest, int, CancellationToken, Task<HttpResponseMessage>>? RespondAsync { get; set; }

    public int Count => Requests.Count;

    /// <summary>A response with the status, a UTF-8 body and the headers, each added where HttpClient keeps it.</summary>
    public static HttpResponseMessage Answer(HttpStatusCode status, string body = "", params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) };
        foreach (var (name, value) in headers)
        {
            if (!response.Headers.TryAddWithoutValidation(name, value))
            {
                response.Content.Headers.Remove(name);
                response.Content.Headers.TryAddWithoutValidation(name, value).Should().BeTrue($"{name} is a response or content header");
            }
        }

        return response;
    }

    /// <summary>A redirect to <paramref name="location"/>, relative or absolute.</summary>
    public static HttpResponseMessage Redirect(HttpStatusCode status, string location) => Answer(status, "", ("Location", location));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var recorded = await RecordedRequest.ReadAsync(request, cancellationToken);
        int before;
        lock (Requests)
        {
            before = Requests.Count;
            Requests.Enqueue(recorded);
        }

        var response = RespondAsync is { } respond
            ? await respond(recorded, before, cancellationToken)
            : Respond?.Invoke(recorded, before) ?? Answer(HttpStatusCode.OK, "ok");
        response.RequestMessage = request;
        return response;
    }
}
