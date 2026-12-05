using System.Collections.Concurrent;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A handler an HttpClient registration adds in front of its primary handler: it records each request it passes on,
/// after <see cref="Stamp"/> changed it, as an application's handler that adds credentials would.
/// </summary>
public sealed class RecordingDelegatingHandler : DelegatingHandler
{
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>Changes the request before it goes on; nothing when null.</summary>
    public Action<HttpRequestMessage>? Stamp { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Stamp?.Invoke(request);
        Requests.Enqueue(await RecordedRequest.ReadAsync(request, cancellationToken));
        return await base.SendAsync(request, cancellationToken);
    }
}
