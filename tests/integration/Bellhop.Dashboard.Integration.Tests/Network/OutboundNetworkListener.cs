using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace Bellhop.Dashboard.Tests.Network;

/// <summary>
/// Hears every outbound network operation the runtime starts in this process, from its own networking event sources:
/// a socket connect, an HTTP request, a host name resolution and a TLS handshake. An EventListener's callback runs on the
/// thread that writes the event, so an operation is heard by the time the call that started it returns, and the event
/// carries the async flow, thread and stack of the code that started it.
/// </summary>
/// <remarks>
/// A UDP datagram sent without connecting the socket first (SendTo) raises none of these events, so it is not heard;
/// neither is a connection made outside the managed socket stack, by native code or another process.
/// </remarks>
internal sealed class OutboundNetworkListener : EventListener
{
    // Each source, and the event it writes when an operation starts.
    private static readonly Dictionary<string, string> _starts = new(StringComparer.Ordinal)
    {
        ["System.Net.Sockets"] = "ConnectStart",
        ["System.Net.Http"] = "RequestStart",
        ["System.Net.NameResolution"] = "ResolutionStart",
        ["System.Net.Security"] = "HandshakeStart",
    };

    private const int _stackFrames = 40;

    private readonly ConcurrentQueue<NetworkEvent> _heard = new();
    private readonly AsyncLocal<bool> _marked = new();

    public IReadOnlyList<NetworkEvent> Heard => [.. _heard];

    public void Clear() => _heard.Clear();

    /// <summary>
    /// Marks the caller's async flow, and every flow started from it that does not suppress the execution context, so
    /// that the events it raises say so.
    /// </summary>
    public void MarkThisFlow() => _marked.Value = true;

    // Also called from the base constructor, for the sources that already exist.
    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (_starts.ContainsKey(eventSource.Name))
        {
            EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (!_starts.TryGetValue(eventData.EventSource.Name, out var start) || eventData.EventName != start)
        {
            return;
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < (eventData.PayloadNames?.Count ?? 0); i++)
        {
            payload[eventData.PayloadNames![i]] = eventData.Payload?[i];
        }

        var stack = new StackTrace(1, fNeedFileInfo: false).ToString().Split(Environment.NewLine).Take(_stackFrames);
        _heard.Enqueue(new NetworkEvent(
            eventData.EventSource.Name,
            start,
            payload,
            _marked.Value,
            Environment.CurrentManagedThreadId,
            Activity.Current?.DisplayName,
            string.Join(Environment.NewLine, stack)));
    }
}
