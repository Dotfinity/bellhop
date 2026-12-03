using Bellhop.Storage;

namespace Bellhop.Nodes;

/// <summary>
/// A metrics sample a running node takes of itself every NodeSampleInterval and writes with
/// <see cref="IJobStore.WriteNodeSampleAsync"/>, for the dashboard's nodes page. Every running node samples itself,
/// with or without the worker.
/// </summary>
public sealed class NodeSample
{
    /// <summary>Gets the id of the node the sample is of.</summary>
    public required string Node { get; init; }

    /// <summary>
    /// Gets when the node took the sample, by its own clock. A node takes at most one sample at a time, so the node and
    /// this time name the sample.
    /// </summary>
    public required DateTimeOffset TakenAt { get; init; }

    /// <summary>
    /// Gets the share of the machine's processor time the node's process used since its previous sample: from 0, idle,
    /// to 1, every processor busy with it for the whole interval.
    /// </summary>
    public required double Cpu { get; init; }

    /// <summary>Gets the process's working set when the sample was taken, in bytes.</summary>
    public required long WorkingSet { get; init; }

    /// <summary>Gets the size of the garbage-collected heap after the latest collection, in bytes.</summary>
    public required long GcHeap { get; init; }

    /// <summary>Gets how many work items waited in the thread pool's queues when the sample was taken.</summary>
    public required long ThreadPoolQueue { get; init; }

    /// <summary>Gets how many jobs the node's worker was running when the sample was taken; 0 on a node without the worker.</summary>
    public required int InFlight { get; init; }

    /// <summary>Gets the most jobs the node's worker runs at once, at least 1; null on a node without the worker.</summary>
    public int? Concurrency { get; init; }

    /// <summary>
    /// Gets the share of the worker's slots that held a job since the previous sample, averaged over the interval: from 0,
    /// no job ran, to 1, every slot busy throughout. Null on a node without the worker, and exactly when
    /// <see cref="Concurrency"/> is.
    /// </summary>
    public double? WorkerUtilisation { get; init; }

    /// <exception cref="ArgumentNullException"><paramref name="sample"/> or its node is null.</exception>
    /// <exception cref="ArgumentException">The node id is not one every store can keep, or only one of the worker's figures is given.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A figure is out of its range, or a share is not a finite number.</exception>
    internal static void Validate(NodeSample sample, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(sample, parameterName);
        JobTransition.RequireNode(sample.Node, parameterName);
        RequireShare(sample.Cpu, parameterName, "The processor share");
        RequireNotNegative(sample.WorkingSet, parameterName, "The working set");
        RequireNotNegative(sample.GcHeap, parameterName, "The GC heap");
        RequireNotNegative(sample.ThreadPoolQueue, parameterName, "The thread-pool queue length");
        RequireNotNegative(sample.InFlight, parameterName, "The in-flight count");
        if (sample.Concurrency is null != sample.WorkerUtilisation is null)
        {
            throw new ArgumentException("A sample gives the worker's concurrency and utilisation both, or neither.", parameterName);
        }

        if (sample.Concurrency is < 1)
        {
            throw new ArgumentOutOfRangeException(parameterName, sample.Concurrency, "The worker's concurrency is at least 1.");
        }

        if (sample.WorkerUtilisation is { } utilisation)
        {
            RequireShare(utilisation, parameterName, "The worker utilisation");
        }
    }

    private static void RequireShare(double value, string parameterName, string what)
    {
        if (!double.IsFinite(value) || value is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, $"{what} is a number from 0 to 1.");
        }
    }

    private static void RequireNotNegative(long value, string parameterName, string what)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, $"{what} is not negative.");
        }
    }
}
