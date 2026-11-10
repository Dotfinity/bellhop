namespace Bellhop;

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

/// <summary>Why a job changed state.</summary>
/// <remarks>Stores keep the member's name, so a member is never renamed.</remarks>
public enum JobTransitionReason
{
    /// <summary>The job was created, enqueued or scheduled.</summary>
    Created,

    /// <summary>The job's scheduled time or retry time passed, by the store's clock, so it was enqueued.</summary>
    Promoted,

    /// <summary>A worker claimed the job to run it.</summary>
    Claimed,

    /// <summary>The job's handler returned without an exception.</summary>
    Succeeded,

    /// <summary>
    /// The job waited longer than UnroutableAfter and no live worker node had a handler for its name, so it was
    /// parked; it was not failed, retried or deleted.
    /// </summary>
    Unroutable,

    /// <summary>A running worker node has a handler for the job's name, so the job left Unroutable and was enqueued.</summary>
    HandlerRegistered,
}
