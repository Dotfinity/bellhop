namespace Bellhop;

/// <summary>
/// Observes jobs' transitions. Register implementations in dependency injection, with any lifetime; every one
/// registered is called with each event, once, on the node that made the transition, after the store write committed.
/// </summary>
/// <remarks>
/// <para>
/// Observers are never part of the state machine: an exception thrown by one is logged and changes nothing, and the
/// next observer is still called. The calls are made in registration order, inside a dependency-injection scope created
/// for the event, and are awaited where the transition was made, so a slow observer delays what comes after it, such as
/// the return of an enqueue call or the start of a handler. Keep them quick.
/// </para>
/// <para>
/// A call is made at most once: an event is lost when the node stops between the commit and the call. Events of one
/// job raised on different code paths, such as an enqueue and the start of a run on the same node, can arrive in either
/// order. Every member does nothing unless implemented, so an observer implements only the events it needs.
/// </para>
/// <para>
/// Observers run outside any job's execution, even when a handler made the call that raised the event:
/// <see cref="IJobContextAccessor"/> shows no job, and a job an observer creates has no parent.
/// </para>
/// </remarks>
public interface IJobEvents
{
    /// <summary>Called when a job was created, by enqueueing or scheduling it, on the node that created it.</summary>
    /// <param name="jobEvent">The job.</param>
    /// <param name="ct">Cancelled when the call that created the job is cancelled.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Called when a worker claimed a job to run it, before its handler runs, on the claiming node.</summary>
    /// <remarks>
    /// The handler waits for this call, while the node keeps renewing the job's lease. So a call that never returns
    /// keeps the job processing on this node, without running it, until the process ends.
    /// </remarks>
    /// <param name="jobEvent">The job and the attempt that starts.</param>
    /// <param name="ct">Cancelled when the worker stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnStarted(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Called when a job was marked succeeded, on the node that ran it.</summary>
    /// <param name="jobEvent">The job and the attempt that succeeded.</param>
    /// <param name="ct">Cancelled when the worker stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Called when an attempt was marked failed and the job will be tried again, on the node that wrote the failure.
    /// The attempt that dead-letters a job raises <see cref="OnDeadLettered"/> instead.
    /// </summary>
    /// <param name="jobEvent">The job, the attempt that failed and its exception.</param>
    /// <param name="ct">Cancelled when the worker stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnFailed(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Called when a job was moved to dead-lettered, on the node that moved it.</summary>
    /// <param name="jobEvent">The job, its last attempt and that attempt's exception, if it threw one.</param>
    /// <param name="ct">Cancelled when the worker stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Called when a job was cancelled, on the node that cancelled it.</summary>
    /// <param name="jobEvent">The job.</param>
    /// <param name="ct">Cancelled when the call or the worker that cancelled the job stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Called when due instants of a recurring job were missed, on the node whose trigger recorded the miss.</summary>
    /// <param name="missed">The recurring job and the instants it missed.</param>
    /// <param name="ct">Cancelled when the worker stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnRecurringMissed(RecurringMissedEvent missed, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A job's transition, as <see cref="IJobEvents"/> hears of it.</summary>
public sealed class JobEvent
{
    /// <summary>Gets the job's id.</summary>
    public required JobId JobId { get; init; }

    /// <summary>Gets the job's stable name, as it is stored.</summary>
    public required string JobName { get; init; }

    /// <summary>Gets the job's queue.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the number of the attempt the transition belongs to; 0 for a job that has not been claimed yet.</summary>
    public required int Attempt { get; init; }

    /// <summary>Gets the id of the node that made the transition, where the event is raised.</summary>
    public required string Node { get; init; }

    /// <summary>Gets the exception the attempt failed with, for a failure or a dead letter; null otherwise.</summary>
    public Exception? Exception { get; init; }
}

/// <summary>A recurring job's missed due instants, as <see cref="IJobEvents.OnRecurringMissed"/> hears of them.</summary>
public sealed class RecurringMissedEvent
{
    /// <summary>Gets the recurring job's name.</summary>
    public required string RecurringJobName { get; init; }

    /// <summary>Gets the due instants that were missed, oldest first.</summary>
    public required IReadOnlyList<DateTimeOffset> MissedInstants { get; init; }

    /// <summary>Gets the id of the node whose trigger recorded the miss, where the event is raised.</summary>
    public required string Node { get; init; }
}
