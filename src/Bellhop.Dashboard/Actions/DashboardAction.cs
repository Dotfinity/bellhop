using Bellhop.Storage;

namespace Bellhop.Dashboard.Actions;

/// <summary>
/// An operate action as its request asked for it, checked at the boundary: what it acts on and how to perform it, or
/// why the request is refused with 400.
/// </summary>
internal sealed class DashboardAction
{
    /// <param name="target">What the audit log says the action acts on.</param>
    /// <param name="performAsync">Performs the action.</param>
    /// <param name="singleWrite">
    /// The action makes at most one store write, so a <see cref="NotSupportedException"/> means nothing changed. An
    /// action of many writes may have made some before one throws it.
    /// </param>
    public DashboardAction(string target, Func<IJobStore, CancellationToken, Task<DashboardActionResult>> performAsync, bool singleWrite = true)
    {
        Target = target;
        PerformAsync = performAsync;
        SingleWrite = singleWrite;
    }

    private DashboardAction(string problem, IReadOnlyDictionary<string, IReadOnlyList<string>>? errors)
    {
        Target = string.Empty;
        Problem = problem;
        Errors = errors;
    }

    /// <summary>What the audit log says the action acts on, such as <c>recurring job "nightly"</c>.</summary>
    public string Target { get; }

    /// <summary>Performs the action on the running node's store; null when the request is refused.</summary>
    public Func<IJobStore, CancellationToken, Task<DashboardActionResult>>? PerformAsync { get; }

    /// <summary>Whether the action makes at most one store write.</summary>
    public bool SingleWrite { get; }

    /// <summary>
    /// Why the request is refused with 400, naming the property; null when it is not. It quotes nothing sent, except
    /// an edit's schedule and time zone, which are checked for control characters and length first.
    /// </summary>
    public string? Problem { get; }

    /// <summary>The refused fields' messages by the field's path, for a refusal that names fields; null otherwise.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Errors { get; }

    public static DashboardAction Refused(string problem) => new(problem, errors: null);

    /// <summary>A refusal whose <paramref name="errors"/> say which fields the request must change, and why.</summary>
    public static DashboardAction Refused(string problem, IReadOnlyDictionary<string, IReadOnlyList<string>> errors) => new(problem, errors);
}
