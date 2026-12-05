using System.Collections.Immutable;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Streaming;

/// <summary>
/// Writes to one open <see cref="DashboardEventStream"/>, each write flushed, under the stream's token: a tick's
/// keep-alive deadline does not cut an event short. Not safe for concurrent use; a stream writes from one tick at a time.
/// </summary>
internal sealed class DashboardEventWriter
{
    private static readonly ImmutableArray<byte> _eventEnd = ImmutableArray.Create("\n\n"u8);

    private readonly HttpResponse _response;
    private readonly TimeProvider _time;
    private readonly CancellationToken _ct;

    internal DashboardEventWriter(HttpResponse response, TimeProvider time, CancellationToken ct)
    {
        _response = response;
        _time = time;
        _ct = ct;
        LastWrite = time.GetTimestamp();
    }

    /// <summary>The timestamp, by the stream's <see cref="TimeProvider"/>, of the last write that ended.</summary>
    public long LastWrite { get; private set; }

    /// <summary>
    /// Writes one event: <paramref name="header"/>, from <see cref="DashboardEventStream.EventHeader"/>, then
    /// <paramref name="data"/>, which must hold no line break, as a JSON document written without indenting does not.
    /// </summary>
    public Task WriteEventAsync(ImmutableArray<byte> header, ReadOnlyMemory<byte> data) =>
        WriteAsync([header.AsMemory(), data, _eventEnd.AsMemory()]);

    internal async Task WriteAsync(ReadOnlyMemory<byte>[] parts)
    {
        foreach (var part in parts)
        {
            await _response.Body.WriteAsync(part, _ct).ConfigureAwait(false);
        }

        await _response.Body.FlushAsync(_ct).ConfigureAwait(false);
        LastWrite = _time.GetTimestamp();
    }
}
