using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// Takes a metrics sample of this node every NodeSampleInterval while it is running, and writes each in one store
/// write, for the dashboard's nodes page. Every running node samples itself, with or without the worker: sampling is
/// the node's own, not a background duty, so it runs on client-only and dashboard-only nodes too.
/// </summary>
/// <remarks>
/// <para>
/// The first sample is taken one interval after the node is running, since the processor share and the worker's
/// utilisation are averages over the interval before each sample. The intervals are counted from when each pass began,
/// so a slow write does not stretch them. Sampling stops as soon as the node starts to stop, so a draining or stopped
/// node writes no sample.
/// </para>
/// <para>
/// A sample whose write fails is dropped and logged, not carried into the next write: a sample describes its moment,
/// and the page shows the gap. The failures do not touch the node's health, which judges the job pipeline; the first is
/// a warning and the rest are logged at Debug, with a warning again once a minute while they last.
/// </para>
/// </remarks>
internal sealed class NodeSampler(IOptions<BellhopOptions> options, NodeIdentity node, TimeProvider time, ILogger<NodeSampler> logger) : IDisposable
{
    private StopSignal? _stopping;
    private Task? _loop;

    /// <summary>Starts sampling, on a node that is running; <paramref name="worker"/> is null on a node without the worker.</summary>
    public void Start(IJobStore store, BellhopWorker? worker)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_loop is not null)
        {
            return;
        }

        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => SampleAsync(store, worker, stopping.Token), CancellationToken.None);
    }

    /// <summary>Stops sampling and waits for a write under way, which is cancelled, to end.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        await loop.WaitAsync(ct).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _loop, null, loop) == loop)
        {
            Interlocked.CompareExchange(ref _stopping, null, stopping);
            stopping.Dispose();
        }
    }

    /// <summary>Ends sampling the host disposes without stopping it first.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();

    // The loop never faults: a stop that awaits it must not throw in place of the drain's own outcome.
    private async Task SampleAsync(IJobStore store, BellhopWorker? worker, CancellationToken stopping)
    {
        try
        {
            await RunAsync(store, worker, stopping).ConfigureAwait(false);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && stopping.IsCancellationRequested))
        {
            BellhopLog.NodeSamplingEnded(logger, exception);
        }
    }

    private async Task RunAsync(IJobStore store, BellhopWorker? worker, CancellationToken stopping)
    {
        var interval = options.Value.NodeSampleInterval;
        var failures = new FailureStreak(time);
        var previous = Reading.Take(time, worker);
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var wait = interval - time.GetElapsedTime(previous.At);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, time, stopping).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }

            try
            {
                // Read inside the try, so a counter that throws is logged like a failed write rather than ending sampling.
                var current = Reading.Take(time, worker);
                var sample = current.Since(previous, time, node.Id, worker?.ConcurrencyLimit);
                previous = current;
                await store.WriteNodeSampleAsync(sample, stopping).ConfigureAwait(false);
                if (failures.Succeeded() is > 0 and var failed)
                {
                    BellhopLog.NodeSampleWriteRecovered(logger, failed);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (failures.Failed())
                {
                    BellhopLog.NodeSampleWriteFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.NodeSampleWriteStillFailing(logger, failures.Count, interval, exception);
                }
            }
        }
    }

    /// <summary>The process's counters at one moment, from which a sample averages over the interval since the one before.</summary>
    private readonly record struct Reading(long At, TimeSpan ProcessorTime, int Running, TimeSpan Held)
    {
        public static Reading Take(TimeProvider time, BellhopWorker? worker)
        {
            var (running, held) = worker?.Usage.Read() ?? (0, TimeSpan.Zero);
            return new Reading(time.GetTimestamp(), Environment.CpuUsage.TotalTime, running, held);
        }

        public NodeSample Since(Reading previous, TimeProvider time, string node, int? concurrency)
        {
            var elapsed = time.GetElapsedTime(previous.At, At);
            return new NodeSample
            {
                Node = node,
                TakenAt = time.GetUtcNow(),
                Cpu = Share(ProcessorTime - previous.ProcessorTime, elapsed * Environment.ProcessorCount),
                WorkingSet = Environment.WorkingSet,
                GcHeap = GC.GetGCMemoryInfo().HeapSizeBytes,
                ThreadPoolQueue = ThreadPool.PendingWorkItemCount,
                // A run's end is counted just after its slot is given back, so a new run can be counted first for a moment.
                InFlight = concurrency is { } limit ? Math.Min(Running, limit) : Running,
                Concurrency = concurrency,
                WorkerUtilisation = concurrency is { } slots ? Share(Held - previous.Held, elapsed * slots) : null,
            };
        }

        // Clamped: the two counters are read a moment apart, and a test's clock need not move with the processor's.
        private static double Share(TimeSpan used, TimeSpan available) =>
            available <= TimeSpan.Zero ? 0 : Math.Clamp(used / available, 0, 1);
    }
}
