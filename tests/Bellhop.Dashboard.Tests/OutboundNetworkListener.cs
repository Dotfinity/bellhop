using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// Hears every outbound network operation the runtime starts in this process, from its own networking event sources:
/// a socket connect, an HTTP request, a host name resolution and a TLS handshake. An EventListener's callback runs on the
/// thread that writes the event, so an operation is heard by the time the call that started it returns.
/// </summary>
internal sealed class OutboundNetworkListener : EventListener
{
    // Each source, and the event it writes when an operation starts.
    private static readonly Dictionary<string, string> Starts = new(StringComparer.Ordinal)
    {
        ["System.Net.Sockets"] = "ConnectStart",
        ["System.Net.Http"] = "RequestStart",
        ["System.Net.NameResolution"] = "ResolutionStart",
        ["System.Net.Security"] = "HandshakeStart",
    };

    private readonly ConcurrentQueue<NetworkEvent> _heard = new();

    public IReadOnlyList<NetworkEvent> Heard => [.. _heard];

    public void Clear() => _heard.Clear();

    // Also called from the base constructor, for the sources that already exist.
    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (Starts.ContainsKey(eventSource.Name))
        {
            EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (Starts.TryGetValue(eventData.EventSource.Name, out var start) && eventData.EventName == start)
        {
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < (eventData.PayloadNames?.Count ?? 0); i++)
            {
                payload[eventData.PayloadNames![i]] = eventData.Payload?[i];
            }

            _heard.Enqueue(new NetworkEvent(eventData.EventSource.Name, start, payload));
        }
    }
}
