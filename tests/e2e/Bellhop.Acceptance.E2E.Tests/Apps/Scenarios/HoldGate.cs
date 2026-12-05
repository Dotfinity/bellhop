using System.Collections.Concurrent;

namespace AcceptanceScenarios;

/// <summary>
/// Holds the runs of <see cref="Hold"/> jobs on this node until the run releases their tag with the <c>release</c>
/// command; a tag released before its job runs here lets that run finish at once.
/// </summary>
public sealed class HoldGate
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new(StringComparer.Ordinal);

    public Task WaitAsync(string tag) => Gate(tag).Task;

    public void Release(string tag) => Gate(tag).TrySetResult();

    private TaskCompletionSource Gate(string tag) =>
        _gates.GetOrAdd(tag, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}
