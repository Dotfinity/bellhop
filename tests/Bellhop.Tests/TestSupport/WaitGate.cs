using System.Collections.Concurrent;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Where wait jobs' handlers report and wait. One per host, so each node's handlers report to their own gate; tests
/// release them before the node stops.
/// </summary>
public sealed class WaitGate
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _gates = new();
    private int _running;
    private int _maxRunning;
    private int _constructed;
    private volatile bool _releasedAll;

    /// <summary>The numbers whose handlers started, in order; a number appears once per execution.</summary>
    public ConcurrentQueue<int> Started { get; } = new();

    /// <summary>The contexts the handlers received, by job number; the latest execution's wins.</summary>
    public ConcurrentDictionary<int, JobContext> Contexts { get; } = new();

    public int Running => Volatile.Read(ref _running);

    public int MaxRunning => Volatile.Read(ref _maxRunning);

    /// <summary>How many wait-job handlers were constructed.</summary>
    public int Constructed => Volatile.Read(ref _constructed);

    public void HandlerConstructed() => Interlocked.Increment(ref _constructed);

    public void Enter(int number, JobContext context)
    {
        Contexts[number] = context;
        Started.Enqueue(number);
        var running = Interlocked.Increment(ref _running);
        int max;
        while (running > (max = Volatile.Read(ref _maxRunning)) && Interlocked.CompareExchange(ref _maxRunning, running, max) != max)
        {
        }
    }

    public void Exit(int number) => Interlocked.Decrement(ref _running);

    public Task WaitAsync(int number) => Gate(number).Task;

    public void Release(int number) => Gate(number).TrySetResult();

    /// <summary>Lets every handler, running or still to come, finish.</summary>
    public void ReleaseAll()
    {
        _releasedAll = true;
        foreach (var gate in _gates.Values)
        {
            gate.TrySetResult();
        }
    }

    private TaskCompletionSource Gate(int number)
    {
        var gate = _gates.GetOrAdd(number, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (_releasedAll)
        {
            gate.TrySetResult();
        }

        return gate;
    }
}
