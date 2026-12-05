using System.Buffers;
using System.Text.Json;
using Bellhop.Dashboard.Views;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The overview the JSON API and the live updates serve: job counts by state, the last minute's successes and failed
/// attempts, the worker nodes, and whether a worker is running.
/// </summary>
/// <remarks>
/// The store is read only for a request, never in the background, so a dashboard nobody views adds no store load
/// for it. However many pages and streams are open, one read serves them all for a PollInterval.
/// </remarks>
internal sealed class DashboardOverview(
    string path, NodeStore node, TimeProvider time, IOptions<BellhopOptions> options, ILogger logger, CancellationToken stopping)
{
    /// <summary>How far back the throughput and failure counts reach.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(1);

    /// <summary>The most worker nodes the overview lists, those of the last 24 hours by id; the nodes page lists the rest.</summary>
    public const int MaxListedNodes = DashboardNodes.PageSize;

    private readonly string _display = DashboardPath.Display(path);
    private readonly Lock _gate = new();
    private readonly FailureStreak _failures = new(time);
    private Snapshot? _last;
    private long? _failedAt;
    private Task<byte[]>? _reading;

    public TimeSpan PollInterval => options.Value.PollInterval;

    /// <summary>
    /// The overview as JSON: the one read last when it is younger than PollInterval, else the read under way, else a
    /// new read. The read is shared, so a request that stops waiting does not cancel it for the others.
    /// </summary>
    /// <exception cref="StoreUnavailableException">The node is not running, or the store could not be read.</exception>
    public Task<byte[]> GetAsync(CancellationToken ct)
    {
        Task<byte[]> reading;
        lock (_gate)
        {
            if (_last is { } last && time.GetElapsedTime(last.ReadAt) < PollInterval)
            {
                return Task.FromResult(last.Json);
            }

            // A failed read answers for a PollInterval too, so an outage does not turn every request into a read.
            // Its own faulted task is handed out, so the exception is captured once however many requests rethrow it.
            if (_failedAt is { } failedAt && time.GetElapsedTime(failedAt) < PollInterval && _reading is { IsFaulted: true } failed)
            {
                return failed.WaitAsync(ct);
            }

            if (_reading is not { IsCompleted: false })
            {
                // Not under the first caller's activity, such as its request's, which may end before the read does.
                using (ExecutionContext.SuppressFlow())
                {
                    _reading = Task.Run(ReadAsync, CancellationToken.None);
                }

                // Every waiter may have gone by the time a read fails; its exception is observed here all the same.
                _ = _reading.ContinueWith(
                    static read => _ = read.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            reading = _reading;
        }

        return reading.WaitAsync(ct);
    }

    private async Task<byte[]> ReadAsync()
    {
        var store = node.Current ?? throw new StoreUnavailableException("The Bellhop node is not running.", null);
        byte[] overview;
        try
        {
            var counts = await store.GetJobCountsAsync(RecentWindow, stopping).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no counts from GetJobCountsAsync.");
            // Whether a worker runs and when one was last seen come from the latest heartbeat of every record; the list is
            // one page of the worker nodes whose heartbeat is within the nodes page's 24 hours, and one more, which says
            // whether others follow.
            var latest = await store.GetLatestHeartbeatAsync(stopping).ConfigureAwait(false);
            var nodes = await store.GetSeenNodePageAsync(counts.At - NodesJson.History, null, null, MaxListedNodes + 1, stopping).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no nodes from GetSeenNodePageAsync.");
            overview = Write(
                counts,
                latest,
                [.. nodes.Take(MaxListedNodes).Select(node => node.Record).OfType<NodeRecord>()],
                nodes.Count > MaxListedNodes,
                options.Value.NodeLostAfter);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw new StoreUnavailableException("The host is stopping.", null);
        }
        catch (Exception exception)
        {
            // Only one read runs at a time, so the streak has one owner.
            if (_failures.Failed())
            {
                DashboardLog.OverviewReadFailed(logger, _display, _failures.Count, exception);
            }
            else
            {
                DashboardLog.OverviewReadStillFailing(logger, _display, _failures.Count, exception);
            }

            lock (_gate)
            {
                _failedAt = time.GetTimestamp();
            }

            throw new StoreUnavailableException("The store could not be read.", exception);
        }

        if (_failures.Succeeded() is > 0 and var failedReads)
        {
            DashboardLog.OverviewReadRecovered(logger, _display, failedReads);
        }

        lock (_gate)
        {
            _last = new Snapshot(overview, time.GetTimestamp());
            _failedAt = null;
        }

        return overview;
    }

    /// <summary><c>GET {path}/api/overview</c>.</summary>
    public async Task WriteAsync(HttpContext context)
    {
        byte[] overview;
        try
        {
            overview = await GetAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (StoreUnavailableException exception)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable, exception.Message).ConfigureAwait(false);
            return;
        }

        await DashboardResponses.JsonAsync(context, overview).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the overview's JSON. A worker is running while the latest heartbeat of the namespace's node records, which
    /// only nodes with the worker write, is within NodeLostAfter at the store's time of the counts, as a record counts
    /// alive (<see cref="NodeRecord.IsAliveAt"/>), a stopped one's included. The caller passes the page of records to list
    /// and whether more follow.
    /// </summary>
    public static byte[] Write(JobCounts counts, DateTimeOffset? latestHeartbeat, IReadOnlyList<NodeRecord> nodes, bool moreNodes, TimeSpan nodeLostAfter)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            writer.WriteStartObject("counts");
            foreach (var state in Enum.GetValues<JobState>())
            {
                writer.WriteNumber(JobStateText.ToText(state), counts.ByState.GetValueOrDefault(state));
            }

            writer.WriteEndObject();

            writer.WriteStartObject("recent");
            writer.WriteNumber("seconds", (long)counts.Window.TotalSeconds);
            writer.WriteNumber("succeeded", counts.Succeeded);
            writer.WriteNumber("failedAttempts", counts.FailedAttempts);
            writer.WriteEndObject();

            writer.WriteStartArray("nodes");
            foreach (var record in nodes)
            {
                writer.WriteStartObject();
                writer.WriteString("node", record.Node);
                writer.WriteBoolean("alive", record.IsAliveAt(counts.At, nodeLostAfter));
                writer.WriteString("lastHeartbeatAt", record.LastHeartbeatAt.ToUniversalTime());
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteBoolean("moreNodes", moreNodes);

            writer.WriteStartObject("worker");
            writer.WriteBoolean("running", latestHeartbeat is { } latest && counts.At - latest < nodeLostAfter);
            if (latestHeartbeat is { } at)
            {
                writer.WriteString("lastSeenAt", at.ToUniversalTime());
            }
            else
            {
                writer.WriteNull("lastSeenAt");
            }

            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private sealed record Snapshot(byte[] Json, long ReadAt);
}
