using System.Buffers;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard;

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

    /// <summary>The most worker nodes the overview lists; the nodes page lists the rest.</summary>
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
                _reading.ContinueWith(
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
            // Every record, as whether a worker runs and when one was last seen are over all of them, and no paged read
            // answers either; only the list is cut to a page.
            var nodes = await store.GetNodesAsync(stopping).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no nodes from GetNodesAsync.");
            var namespaceName = options.Value.Namespace;
            overview = Write(counts, nodes.Where(record => record.BelongsTo(namespaceName)).ToList(), options.Value.NodeLostAfter);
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
    /// Writes the overview's JSON. A worker is running while any node record, which only nodes with the worker write,
    /// had a heartbeat within NodeLostAfter at the store's time of the counts. The caller passes only the records of
    /// the node's namespace; the first <see cref="MaxListedNodes"/> by id are listed, and <c>moreNodes</c> says whether
    /// others are left out.
    /// </summary>
    public static byte[] Write(JobCounts counts, IReadOnlyList<NodeRecord> nodes, TimeSpan nodeLostAfter)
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

            var running = false;
            DateTimeOffset? lastSeen = null;
            var listed = 0;
            writer.WriteStartArray("nodes");
            foreach (var record in nodes.OrderBy(n => n.Node, StringComparer.Ordinal))
            {
                var alive = record.IsAliveAt(counts.At, nodeLostAfter);
                running |= alive;
                lastSeen = lastSeen is { } seen && seen >= record.LastHeartbeatAt ? seen : record.LastHeartbeatAt;
                if (listed == MaxListedNodes)
                {
                    continue;
                }

                listed++;
                writer.WriteStartObject();
                writer.WriteString("node", record.Node);
                writer.WriteBoolean("alive", alive);
                writer.WriteString("lastHeartbeatAt", record.LastHeartbeatAt.ToUniversalTime());
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteBoolean("moreNodes", nodes.Count > listed);

            writer.WriteStartObject("worker");
            writer.WriteBoolean("running", running);
            if (lastSeen is { } at)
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
