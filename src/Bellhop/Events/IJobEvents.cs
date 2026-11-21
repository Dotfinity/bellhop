using Bellhop.Execution;

namespace Bellhop.Events;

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
    /// <summary>
    /// Called when a job was created, by enqueueing or scheduling it, adding it as a continuation or storing it as a step
    /// of a chain, on the node that created it: once per job, whatever state it was stored in, so a continuation stored
    /// awaiting or cancelled raises it too, and one its parent's outcome enqueues later does not raise it again.
    /// </summary>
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

    /// <summary>
    /// Called when a job was cancelled, on the node that cancelled it. A continuation cancelled because of its parent's
    /// outcome, a chain step cancelled with the step before it included, raises it on the node whose write moved the
    /// parent, after the parent's own event; one added behind a parent whose outcome cancels it raises it when it is
    /// added, after OnEnqueued. When the store's answer to the parent's write was lost and a retry found the write made,
    /// the continuations it cancelled raise none, as the store does not report them twice.
    /// </summary>
    /// <param name="jobEvent">The job.</param>
    /// <param name="ct">Cancelled when the call or the worker that cancelled the job stops.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Called when due instants of a recurring job were missed, on the node whose write recorded the miss: a trigger that
    /// ran more than <see cref="BellhopOptions.MisfireThreshold"/> after them, or a schedule change, pause, orphaning or
    /// removal that passed over instants no trigger had run yet.
    /// </summary>
    /// <param name="missed">The recurring job and the instants it missed.</param>
    /// <param name="ct">Cancelled when the worker stops, or when the call whose write recorded the miss is cancelled.</param>
    /// <returns>A task that completes when the observer is done.</returns>
    Task OnRecurringMissed(RecurringMissedEvent missed, CancellationToken ct) => Task.CompletedTask;
}
