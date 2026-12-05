using System.Collections.Immutable;
using Bellhop.Dashboard.Streaming;
using Bellhop.Dashboard.Views;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's nodes: a page of the namespace's nodes seen in the last 24 hours, each with its heartbeat, its latest
/// metrics sample and its last 24 hours of samples, read from the store as <see cref="DashboardStoreReads"/> says, and a stream of the same
/// page, read again once per NodeSampleInterval, since samples change no faster.
/// </summary>
/// <remarks>
/// The store is read only for a request or an open stream, never in the background. Samples are written by every
/// running node whether or not the dashboard is viewed; that is the node's load, not the dashboard's.
/// </remarks>
internal sealed class DashboardNodes(DashboardStoreReads reads, DashboardEventStream streams, IOptions<BellhopOptions> options, TimeProvider time)
{
    /// <summary>
    /// The most nodes one page lists. Smaller than the other lists' pages: each node brings up to a day of samples, 5,760
    /// at the default NodeSampleInterval, all read to chart it, and the stream reads the page again each interval.
    /// </summary>
    public const int PageSize = 25;

    /// <summary>Every query parameter the list read and the stream take, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> ListParameters = ["after"];

    private static readonly ImmutableArray<byte> _nodesEvent = DashboardEventStream.EventHeader("nodes");
    private static readonly TimeSpan _maxSlack = TimeSpan.FromSeconds(1);

    /// <summary><c>GET {path}/api/nodes</c>: the page of nodes after the query's <c>after</c>.</summary>
    public async Task WriteListAsync(HttpContext context)
    {
        if (FindPageProblem(context.Request.QueryString.Value, out var after) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            if (await ReadAsync(store, after, ct).ConfigureAwait(false) is { } json)
            {
                await DashboardResponses.JsonAsync(context, json).ConfigureAwait(false);
            }
            else
            {
                await DashboardStoreReads.WriteFailedAsync(context).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET {path}/api/nodes/events</c>: the page of nodes after the query's <c>after</c> as a Server-Sent Events
    /// stream, a <c>nodes</c> event each NodeSampleInterval, read from the store no more often. The query is checked and
    /// the first read made before the stream opens, so a refused query gets the list's 400 and a store that cannot be
    /// read the list's 503; the stream ends when the dashboard cannot write what the store returned, so a reconnect gets
    /// the list's 500.
    /// </summary>
    public async Task StreamAsync(HttpContext context)
    {
        if (FindPageProblem(context.Request.QueryString.Value, out var after) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            var interval = options.Value.NodeSampleInterval;
            var readAt = time.GetTimestamp();
            var pending = await ReadAsync(store, after, ct).ConfigureAwait(false);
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
                var json = pending ?? await ReadAsync(reads.CurrentStore(), after, tickCt).ConfigureAwait(false);
                pending = null;
                if (json is not { } nodes)
                {
                    return false;
                }

                await writer.WriteEventAsync(_nodesEvent, nodes).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private static TimeSpan Slack(TimeSpan interval) => interval / 10 < _maxSlack ? interval / 10 : _maxSlack;

    /// <summary>The page of nodes as JSON; null, logged, when the dashboard cannot write what the store returned.</summary>
    /// <exception cref="StoreUnavailableException">The store could not be read; the failure is logged.</exception>
    private async Task<ReadOnlyMemory<byte>?> ReadAsync(IJobStore store, string? after, CancellationToken ct)
    {
        // The samples' window is judged by this node's clock, as each sample's time is its own node's; heartbeats are
        // stamped by the store's clock, so their window, and whether a node is alive, are judged by it.
        var now = time.GetUtcNow();
        var storeNow = await reads.ReadAsync(store.GetUtcNowAsync, ct).ConfigureAwait(false);

        // One more than the page holds, which says whether another page follows.
        var seen = await reads.ReadAsync(
            async c => await store.GetSeenNodePageAsync(storeNow - NodesJson.History, now - NodesJson.History, after, PageSize + 1, c).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no nodes from GetSeenNodePageAsync."),
            ct).ConfigureAwait(false);
        var page = seen.Take(PageSize).ToList();
        var next = seen.Count > PageSize ? page[^1].Node : null;
        IReadOnlyList<NodeSample> samples = page.Count == 0
            ? []
            : await reads.ReadAsync(
                async c => await store.GetSamplesOfNodesAsync(now - NodesJson.History, [.. page.Select(node => node.Node)], c).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no samples from GetSamplesOfNodesAsync."),
                ct).ConfigureAwait(false);
        var records = page.Select(node => node.Record).OfType<NodeRecord>().ToList();
        var settings = options.Value;
        return reads.TrySerialize(writer => NodesJson.Write(writer, records, samples, now, storeNow, settings.NodeLostAfter, settings.NodeSampleInterval, next));
    }

    private static string? FindPageProblem(string? queryString, out string? after)
    {
        after = null;
        if (DashboardQuery.FindProblem(queryString, ListParameters, "the nodes list", out var values) is { } problem)
        {
            return problem;
        }

        after = values.GetValueOrDefault("after");
        return after is not null && JobTransition.FindNodeProblem(after) is { } afterProblem
            ? $"The query parameter after is not a node id. {afterProblem}"
            : null;
    }
}
