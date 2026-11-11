using Bellhop.Jobs;

namespace Bellhop.Execution;

/// <summary>The AsyncLocal-backed accessor, per Bellhop instance.</summary>
internal sealed class JobContextAccessor : IJobContextAccessor
{
    // A holder, so ending an execution also clears the context for work it started that outlives it.
    private readonly AsyncLocal<Holder?> _current = new();

    public JobContext? JobContext => _current.Value?.Context;

    /// <summary>
    /// Makes <paramref name="context"/> current for the calling async flow. Call it inside the execution's own async
    /// method, so the caller's flow never sees it, and end it when the execution ends.
    /// </summary>
    public IDisposable Enter(JobContext context)
    {
        var holder = new Holder { Context = context };
        _current.Value = holder;
        return holder;
    }

    /// <summary>
    /// Hides the current execution from the calling async flow. Call it inside an async method of its own, so the
    /// caller's flow, such as a handler's, still sees its execution once that method returns.
    /// </summary>
    public void Suppress() => _current.Value = null;

    private sealed class Holder : IDisposable
    {
        public JobContext? Context { get; set; }

        public void Dispose() => Context = null;
    }
}
