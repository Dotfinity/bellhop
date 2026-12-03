using System.Collections.Immutable;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard;

/// <summary>
/// The JSON API's nodes: each node of the namespace with its heartbeat, its latest metrics sample and its last 24 hours
/// of samples, read from the store as <see cref="DashboardStoreReads"/> says, and a stream of the same, read again once
/// per NodeSampleInterval, since samples change no faster.
/// </summary>
/// <remarks>
/// The store is read only for a request or an open stream, never in the background. Samples are written by every
/// running node whether or not the dashboard is viewed; that is the node's load, not the dashboard's.
/// </remarks>
internal sealed class DashboardNodes(DashboardStoreReads reads, DashboardEventStream streams, IOptions<BellhopOptions> options, TimeProvider time)
{
    private static readonly ImmutableArray<byte> NodesEvent = DashboardEventStream.EventHeader("nodes");
    private static readonly TimeSpan MaxSlack = TimeSpan.FromSeconds(1);

    /// <summary><c>GET {path}/api/nodes</c>.</summary>
    public Task WriteListAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            if (await ReadAsync(store, ct).ConfigureAwait(false) is { } json)
            {
                await DashboardResponses.JsonAsync(context, json).ConfigureAwait(false);
            }
            else
            {
                await DashboardStoreReads.WriteFailedAsync(context).ConfigureAwait(false);
            }
        });

    /// <summary>
    /// <c>GET {path}/api/nodes/events</c>: the nodes as a Server-Sent Events stream, a <c>nodes</c> event each
    /// NodeSampleInterval, read from the store no more often. The first read is made before the stream opens, so a store that cannot be read gets the list's
    /// 503; the stream ends when the dashboard cannot write what the store returned, so a reconnect gets the list's 500.
    /// </summary>
    public Task StreamAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var interval = options.Value.NodeSampleInterval;
            var readAt = time.GetTimestamp();
            var pending = await ReadAsync(store, ct).ConfigureAwait(false);
            if (pending is null)
            {
                await DashboardStoreReads.WriteFailedAsync(context).ConfigureAwait(false);
                return;
            }

            await streams.RunAsync(context, interval, async (writer, tickCt) =>
            {
                // The stream also ticks for its keep-alive, every 15 seconds, so a longer interval reads only once due.
                // A tenth of the interval, at most a second, allows for a timer that wakes a moment early.
                if (pending is null && time.GetElapsedTime(readAt) < interval - Slack(interval))
                {
                    return true;
                }

                if (pending is null)
                {
                    readAt = time.GetTimestamp();
                }

                // The first tick sends what the read before the stream opened found.
                var json = pending ?? await ReadAsync(reads.CurrentStore(), tickCt).ConfigureAwait(false);
                pending = null;
                if (json is not { } nodes)
                {
                    return false;
                }

                await writer.WriteEventAsync(NodesEvent, nodes).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        });

    private static TimeSpan Slack(TimeSpan interval) => interval / 10 < MaxSlack ? interval / 10 : MaxSlack;

    /// <summary>The nodes as JSON; null, logged, when the dashboard cannot write what the store returned.</summary>
    /// <exception cref="StoreUnavailableException">The store could not be read; the failure is logged.</exception>
    private async Task<ReadOnlyMemory<byte>?> ReadAsync(IJobStore store, CancellationToken ct)
    {
        // The window is judged by this node's clock, as each sample's time is its own node's.
        var now = time.GetUtcNow();
        var records = await reads.ReadAsync(
            async ct => await store.GetNodesAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no nodes from GetNodesAsync."),
            ct).ConfigureAwait(false);
        var samples = await reads.ReadAsync(
            async ct => await store.GetNodeSamplesAsync(now - NodesJson.History, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no samples from GetNodeSamplesAsync."),
            ct).ConfigureAwait(false);

        // Heartbeats are stamped by the store's clock, so whether a node is alive is judged by it too.
        var storeNow = await reads.ReadAsync(store.GetUtcNowAsync, ct).ConfigureAwait(false);
        var settings = options.Value;
        var namespaceName = settings.Namespace;
        var mine = records.Where(record => record.BelongsTo(namespaceName)).ToList();
        return reads.TrySerialize(writer => NodesJson.Write(writer, mine, samples, now, storeNow, settings.NodeLostAfter, settings.NodeSampleInterval));
    }
}
