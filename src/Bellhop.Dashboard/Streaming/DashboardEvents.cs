using System.Collections.Immutable;
using Bellhop.Dashboard.Endpoints;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Streaming;

/// <summary>
/// <c>GET {path}/api/events</c>: the live updates, a Server-Sent Events stream. It sends the overview as soon as it
/// can read it, and again each time it changes, checked once per PollInterval.
/// </summary>
/// <remarks>
/// The stream reads the store only while it is open, through the overview's shared read, and ends as every
/// <see cref="DashboardEventStream"/> does.
/// </remarks>
internal sealed class DashboardEvents(DashboardOverview overview, DashboardEventStream stream)
{
    private static readonly ImmutableArray<byte> _overviewEvent = DashboardEventStream.EventHeader("overview");

    public Task StreamAsync(HttpContext context)
    {
        byte[]? sent = null;
        return stream.RunAsync(context, overview.PollInterval, async (writer, ct) =>
        {
            // The shared read carries on for the other requests when this one stops waiting for it.
            var current = await overview.GetAsync(ct).ConfigureAwait(false);
            if (sent is null || !current.AsSpan().SequenceEqual(sent))
            {
                await writer.WriteEventAsync(_overviewEvent, current).ConfigureAwait(false);
                sent = current;
            }

            return true;
        });
    }
}
