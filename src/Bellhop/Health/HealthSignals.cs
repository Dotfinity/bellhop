using Microsoft.Extensions.Options;

namespace Bellhop.Health;

/// <summary>
/// What the worker reports for the health check as it runs: whether its processing loops keep failing, and its failed
/// attempts and dead letters within their windows. Every node has one; on a node without the worker nothing reports to
/// it, so it never fails a check.
/// </summary>
/// <remarks>
/// Thread-safe: the claim loop, the jobs it runs, the duties and the health check use it at once. The options are read
/// on first use, not when it is created, so resolving the worker never validates them before the host does.
/// </remarks>
internal sealed class HealthSignals(IOptions<BellhopOptions> options, TimeProvider time)
{
    private readonly Lock _gate = new();
    private EventWindow? _failures;
    private EventWindow? _deadLetters;

    /// <summary>The claim loop's claims.</summary>
    public StallWatch Claims { get; } = new("claims");

    /// <summary>The promotion of due scheduled and failed jobs.</summary>
    public StallWatch Promotion { get; } = new("the promotion of due jobs");

    /// <summary>The recovery of jobs whose lease has ended.</summary>
    public StallWatch Recovery { get; } = new("lease recovery");

    /// <summary>The loops that have failed enough passes in a row to stall processing.</summary>
    public IReadOnlyList<StallWatch> StalledLoops() => [.. new[] { Claims, Promotion, Recovery }.Where(loop => loop.IsStalled)];

    /// <summary>Counts an attempt that ended with an exception, including one that dead-letters its job.</summary>
    public void AttemptFailed()
    {
        lock (_gate)
        {
            Failures.Record();
        }
    }

    /// <summary>Counts a job this node dead-lettered.</summary>
    public void JobDeadLettered()
    {
        lock (_gate)
        {
            DeadLetters.Record();
        }
    }

    /// <summary>Whether more attempts failed within FailureWindow than FailureThreshold allows.</summary>
    public bool FailuresExceeded()
    {
        lock (_gate)
        {
            return Failures.IsExceeded();
        }
    }

    /// <summary>Whether more jobs were dead-lettered within DeadLetterGrowthWindow than DeadLetterGrowthThreshold allows.</summary>
    public bool DeadLettersExceeded()
    {
        lock (_gate)
        {
            return DeadLetters.IsExceeded();
        }
    }

    private EventWindow Failures =>
        _failures ??= new EventWindow(time, options.Value.FailureThreshold, options.Value.FailureWindow);

    private EventWindow DeadLetters =>
        _deadLetters ??= new EventWindow(time, options.Value.DeadLetterGrowthThreshold, options.Value.DeadLetterGrowthWindow);
}
