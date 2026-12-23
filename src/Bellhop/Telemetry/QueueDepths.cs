using System.Diagnostics.Metrics;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Telemetry;

/// <summary>
/// The depths the queue-depth gauge reports: the store's count of enqueued jobs per queue, as last read, and 0 for each
/// queue this node's worker claims from that has none; nothing until a read has come back.
/// </summary>
/// <remarks>
/// A collection never waits for the store: it reports the depths read last and, when they are older than PollInterval,
/// starts one read in the background for the next collection. So the store is read only while something collects the
/// gauge, at most once per PollInterval however often it is collected, and a node nobody collects from adds no query.
/// A read that fails keeps the last depths, and is logged as the claim loop's failures are.
/// </remarks>
internal sealed class QueueDepths(NodeStore node, TimeProvider time, IOptions<BellhopOptions> options, ILogger<QueueDepths> logger)
    : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _disposed = new();
    private readonly FailureStreak _failures = new(time);
    private IReadOnlyDictionary<string, long>? _depths;
    private IReadOnlySet<string> _included = new HashSet<string>();
    private long? _readAt;
    private bool _reading;

    /// <summary>Reports <paramref name="queues"/> from now on, as 0 while the store has no enqueued job in them.</summary>
    public void Include(IReadOnlyList<string> queues)
    {
        lock (_gate)
        {
            _included = new HashSet<string>([.. _included, .. queues], StringComparer.Ordinal);
        }
    }

    /// <summary>The gauge's callback: the depths read last, per queue in ordinal order.</summary>
    public IEnumerable<Measurement<long>> Read()
    {
        ReadIfStale();
        IReadOnlyDictionary<string, long>? depths;
        IReadOnlySet<string> included;
        lock (_gate)
        {
            depths = _depths;
            included = _included;
        }

        // Until a read has come back, an empty queue and an unknown one would look alike.
        if (depths is null)
        {
            return [];
        }

        return depths.Keys.Union(included, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(queue => new Measurement<long>(depths.GetValueOrDefault(queue), new KeyValuePair<string, object?>(TelemetryNames.Destination, queue)))
            .ToList();
    }

    public void Dispose() => _disposed.Cancel();

    private void ReadIfStale()
    {
        lock (_gate)
        {
            if (_reading || _disposed.IsCancellationRequested ||
                (_readAt is { } at && time.GetElapsedTime(at) < options.Value.PollInterval))
            {
                return;
            }

            _reading = true;
            _readAt = time.GetTimestamp();
        }

        // Not under the collector's activity, such as a scrape request's, which ends before the read does.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(ReadAsync, CancellationToken.None);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            // Before the node runs, and after a failed start, there is no store to read.
            if (node.Current is not { } store)
            {
                return;
            }

            var depths = await ReadAllAsync(store, _disposed.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _depths = depths;
            }

            if (_failures.Succeeded() is > 0 and var failedReads)
            {
                BellhopLog.QueueDepthReadRecovered(logger, failedReads);
            }
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
            // The node's services are being disposed.
        }
        catch (Exception exception)
        {
            _failures.Log(
                exception,
                (count, e) => BellhopLog.QueueDepthReadFailed(logger, count, e),
                (count, e) => BellhopLog.QueueDepthReadStillFailing(logger, count, e));
        }
        finally
        {
            lock (_gate)
            {
                _reading = false;
            }
        }
    }

    private static async Task<Dictionary<string, long>> ReadAllAsync(IJobStore store, CancellationToken ct)
    {
        var depths = new Dictionary<string, long>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var page = await store.GetQueuesAsync(after, StorePages.MaxCount, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no list from {nameof(IJobStore.GetQueuesAsync)}; it must return the queues after the name given.");
            foreach (var queue in page.Where(q => q.Depth > 0))
            {
                depths[queue.Name] = queue.Depth;
            }

            if (page.Count < StorePages.MaxCount)
            {
                return depths;
            }

            after = page[^1].Name;
        }
    }
}
