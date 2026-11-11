using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>One change of a job's state, as its history records it.</summary>
public sealed class JobTransition
{
    /// <summary>The longest node id, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxNodeLength = 200;

    /// <summary>Gets the state the job left; null for the transition that created it.</summary>
    public JobState? From { get; init; }

    /// <summary>Gets the state the job entered.</summary>
    public required JobState To { get; init; }

    /// <summary>Gets when the job changed state, by the store's clock.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Gets the id of the node that made the change.</summary>
    public required string Node { get; init; }

    /// <summary>Gets why the job changed state.</summary>
    public required JobTransitionReason Reason { get; init; }

    /// <summary>
    /// Gets the exception of the failed attempt this transition ended, whose node ran that attempt; null for a transition
    /// that ended no failed attempt.
    /// </summary>
    public JobFailure? Failure { get; init; }

    /// <summary>
    /// Why a node id cannot be stored, or null when it can. It never quotes the value, so control characters in it
    /// cannot reach a log line or an exception message.
    /// </summary>
    internal static string? FindNodeProblem(string node) => NewJob.FindIdentifierProblem(node, MaxNodeLength);

    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a node id every store can keep.</exception>
    internal static void RequireNode(string node, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(node, parameterName);
        if (FindNodeProblem(node) is { } problem)
        {
            throw new ArgumentException($"The node id is not valid. {problem}", parameterName);
        }
    }
}
