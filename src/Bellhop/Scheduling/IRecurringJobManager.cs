using Bellhop.Jobs;
using Bellhop.Serialization;

namespace Bellhop.Scheduling;

/// <summary>
/// Manages recurring jobs at runtime: adds and edits jobs defined at runtime, pauses, resumes, triggers and removes jobs,
/// lists them, previews their next occurrences and reads their last outcome. It is registered by <see cref="BellhopBuilder.AddClient"/> and by
/// <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/>; replace it with a test double to test code that
/// uses it.
/// </summary>
/// <remarks>
/// <para>
/// Recurring job names are unique across origins. A job defined in code can be paused and resumed, but its definition
/// can be edited only when it is marked <see cref="RecurringJobOptions.AllowRuntimeOverride"/>, and it can be removed
/// only once it is orphaned, because the next start would create it again. A job defined in configuration, under
/// <c>Bellhop:RecurringJobs</c>, is treated exactly alike: its entry's AllowRuntimeOverride lets it be edited here,
/// and an edit lasts until the entry itself changes.
/// </para>
/// <para>
/// Every write is one compare-and-set on the job as the call read it. A write that loses to another changes nothing;
/// the call then reads the job again and decides anew, as a new call would, so it may find the change no longer needed
/// or refused. A call whose writes keep losing, ten times in a row, throws <see cref="RecurringJobRejectedException"/>
/// with <see cref="RecurringJobRejection.Changed"/>. Every refusal of this kind changes nothing. Times come from the
/// store's clock.
/// </para>
/// <para>
/// A pause, a removal, or an edit that changes the schedule, of an Active job whose next run has already passed with no
/// trigger run for it, misses the instants it passes over: the same write records them in the store
/// (<see cref="Storage.IJobStore.GetRecurringMissesAsync"/>), the miss is logged, and
/// <see cref="Events.IJobEvents.OnRecurringMissed"/> is raised on this node.
/// </para>
/// <para>
/// A schedule given here is text that every node can read: a cron expression of 5 or 6 fields, or <c>@every</c> and an
/// interval such as <c>@every 00:15:00</c> (see <see cref="Schedule.Parse(string)"/>).
/// <see cref="RecurringJobOptions.OrphanPolicy"/> and <see cref="RecurringJobOptions.AllowRuntimeOverride"/> belong to
/// jobs defined in code or configuration: a job added here keeps the defaults, and an edit keeps the stored values.
/// </para>
/// <para>
/// It works once the node is running, as <see cref="IJobClient"/> does; earlier calls fail with
/// <see cref="InvalidOperationException"/>. A call that fails because the store failed is logged and thrown, and may
/// have made its change.
/// </para>
/// </remarks>
public interface IRecurringJobManager
{
    /// <summary>
    /// Adds a recurring job defined at runtime, Active, next due at its schedule's first occurrence after now within its
    /// validity window. Fails when a recurring job of any origin has the name.
    /// </summary>
    /// <typeparam name="TJob">The registered job type each occurrence creates.</typeparam>
    /// <param name="name">The recurring job's name, unique among recurring jobs of every origin.</param>
    /// <param name="schedule">The schedule's text.</param>
    /// <param name="job">The payload each occurrence gets, or null for none.</param>
    /// <param name="options">The time mode, zone and policies; UTC and the default policies when null.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes once the job is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="schedule"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name is not one a store can keep, the schedule cannot be read, or the time mode, zone, a policy or the
    /// validity window is not valid; the message says what is wrong.
    /// </exception>
    /// <exception cref="RecurringJobRejectedException">
    /// A recurring job with the name is stored (<see cref="RecurringJobRejection.NameTaken"/>, naming its origin), or
    /// was added and removed again while the call ran (<see cref="RecurringJobRejection.Changed"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The job type is not registered, the node is not running, or another application's namespace on the store holds a
    /// recurring job with the name: recurring job names are unique across the store.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="NotSupportedException">The store cannot keep one of the options, such as a MaxQueuedOccurrences other than 1; nothing was stored or changed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task AddAsync<TJob>(
        string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>
    /// Adds a recurring job defined at runtime as <see cref="AddAsync{TJob}"/> does when no job has the name, and
    /// otherwise stores the new definition of the stored job: its schedule, time mode and zone, misfire and overlap
    /// policies, validity window and payload. The job keeps its origin, state and job type. Its next run is unchanged,
    /// unless the schedule, time mode, zone or validity window changed, when it is the new schedule's first occurrence
    /// in the window after now and no occurrence of the old schedule is caught up.
    /// </summary>
    /// <typeparam name="TJob">The registered job type each occurrence creates; for a stored job, its own job type.</typeparam>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="schedule">The schedule's text.</param>
    /// <param name="job">The payload each occurrence gets, or null for none.</param>
    /// <param name="options">The time mode, zone and policies; UTC and the default policies when null.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the job was added; false when the stored job was updated, or already had this definition.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="schedule"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name is not one a store can keep, the schedule cannot be read, the time mode, zone, a policy or the validity
    /// window is not valid, or the stored job creates another job type; the message says what is wrong.
    /// </exception>
    /// <exception cref="RecurringJobRejectedException">
    /// The stored job is defined in code and not marked AllowRuntimeOverride (<see cref="RecurringJobRejection.DefinedInCode"/>),
    /// is defined in configuration and not marked AllowRuntimeOverride (<see cref="RecurringJobRejection.DefinedInConfiguration"/>), is orphaned
    /// (<see cref="RecurringJobRejection.Orphaned"/>), or kept changing while the call ran, or was added while it ran
    /// (<see cref="RecurringJobRejection.Changed"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The job type is not registered, the node is not running, or another application's namespace on the store holds a
    /// recurring job with the name: recurring job names are unique across the store.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="NotSupportedException">The store cannot keep one of the options, such as a MaxQueuedOccurrences other than 1; nothing was stored or changed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> AddOrUpdateAsync<TJob>(
        string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>
    /// Removes a recurring job defined at runtime, in any state, or an orphaned one of any origin. A job defined in code
    /// and declared again by a node is created again by that node.
    /// </summary>
    /// <remarks>
    /// Its waiting occurrences are skipped with <see cref="RecurringOccurrenceSkipReason.Removed"/> in the same write, so
    /// none of them starts; an occurrence that started, and its job, are left as they are.
    /// </remarks>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the job was removed; false when no job with the name is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="RecurringJobRejectedException">
    /// The job is defined in code or configuration and not orphaned, so it would be created again at the next start
    /// (<see cref="RecurringJobRejection.WouldBeRecreated"/>), or it kept changing while the call ran
    /// (<see cref="RecurringJobRejection.Changed"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> RemoveAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Triggers a recurring job now, of any origin and in any state, optionally with another payload: it creates an
    /// occurrence at once and decides it by the job's overlap policy, as a scheduled occurrence is decided. The job's
    /// definition, state and next run are not changed, and the stored payload stays as it is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An earlier occurrence of the job is in the way while it waits, or while its job is not Succeeded, DeadLettered,
    /// Cancelled or Unroutable; a job waiting for its retry is in the way. With nothing in the way the occurrence starts:
    /// its job is enqueued. Otherwise <see cref="OverlapPolicy.Skip"/> skips it,
    /// <see cref="OverlapPolicy.Queue"/> makes it wait for the earlier ones to finish, or skips it once
    /// <see cref="RecurringJobOptions.MaxQueuedOccurrences"/> occurrences wait, <see cref="OverlapPolicy.Allow"/> starts
    /// it beside them, and <see cref="OverlapPolicy.CancelPrevious"/> starts it and cancels the earlier unfinished jobs,
    /// at once or, for a processing one, by requesting its cancellation. Whenever an occurrence starts, an earlier
    /// occurrence's Unroutable job is cancelled as superseded. All of this is one write, so concurrent triggers of one
    /// job are decided one after another.
    /// </para>
    /// <para>
    /// A skip is an answer, not a failure: the call returns the skipped occurrence and fails no job. The occurrence's job
    /// is built as an enqueue of the job type builds it, with the job type's queue, priority, retries and timeout and no
    /// unique key. Waiting occurrences start one at a time, in the order they were created, on a worker node within
    /// about PollInterval of the earlier ones finishing. Under Inline execution an occurrence that starts runs before the
    /// call returns, as an enqueue's job does, unless it is deferred behind its concurrency key or held back by its rate
    /// limit.
    /// </para>
    /// </remarks>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="job">The payload this occurrence gets in place of the stored one, an instance of the job's job type; null for the stored one.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The occurrence as the store decided it: started with its job's id, waiting, or skipped with the reason.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name is not a valid recurring job name, or <paramref name="job"/> is not of the job's job type.
    /// </exception>
    /// <exception cref="RecurringJobRejectedException">No job with the name is stored (<see cref="RecurringJobRejection.NotFound"/>).</exception>
    /// <exception cref="InvalidOperationException">The node is not running, or the job's job type is not registered on this node.</exception>
    /// <exception cref="JobPayloadException">
    /// The serializer could not write <paramref name="job"/>, or, for a job with no payload, could not read its job type
    /// from an empty JSON object.
    /// </exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="NotSupportedException">The store cannot keep occurrences; nothing was changed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<RecurringOccurrence> TriggerAsync(string name, object? job = null, CancellationToken ct = default);

    /// <summary>Pauses an Active recurring job of any origin: it creates no occurrence until it is resumed. Its next run is kept.</summary>
    /// <remarks>
    /// Its waiting occurrences are skipped with <see cref="RecurringOccurrenceSkipReason.Paused"/> in the same write, so
    /// none of them starts, not even after a resume; an occurrence that started, and its job, are left as they are.
    /// </remarks>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the job was Active and is now Paused; false when it already was Paused.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="RecurringJobRejectedException">
    /// No job with the name is stored (<see cref="RecurringJobRejection.NotFound"/>), the job is orphaned
    /// (<see cref="RecurringJobRejection.Orphaned"/>), or it kept changing while the call ran (<see cref="RecurringJobRejection.Changed"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> PauseAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Resumes a Paused recurring job of any origin: it is Active again, next due at its schedule's first occurrence
    /// after now. Instants that fell due while it was paused are not caught up.
    /// </summary>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the job was Paused and is now Active; false when it already was Active.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="RecurringJobRejectedException">
    /// No job with the name is stored (<see cref="RecurringJobRejection.NotFound"/>), the job is orphaned
    /// (<see cref="RecurringJobRejection.Orphaned"/>), or it kept changing while the call ran (<see cref="RecurringJobRejection.Changed"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running, or this node cannot evaluate the job's schedule.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> ResumeAsync(string name, CancellationToken ct = default);

    /// <summary>Reads every stored recurring job, of every origin and state, ordered by name.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The recurring jobs as the store has them now; empty when there are none.</returns>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringJobRecord>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Computes a recurring job's next occurrences from its stored schedule, in its own time mode and zone. For an Active
    /// job the list starts at its next run, even when that has passed and the occurrence is still to be created; for a
    /// Paused or orphaned job, which would run again from now, it starts at the schedule's first occurrence after now.
    /// </summary>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="count">How many occurrences to compute, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The occurrences as UTC instants, strictly increasing; fewer than <paramref name="count"/> when the schedule has no
    /// more.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="RecurringJobRejectedException">No job with the name is stored (<see cref="RecurringJobRejection.NotFound"/>).</exception>
    /// <exception cref="InvalidOperationException">The node is not running, or this node cannot evaluate the job's schedule.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count, CancellationToken ct = default);

    /// <summary>Reads the outcome last recorded for a recurring job: how one of its occurrences ended.</summary>
    /// <remarks>
    /// An outcome is recorded when an occurrence's job succeeds, is dead-lettered or is cancelled, for any reason, and when
    /// an occurrence is skipped, for any reason; each replaces the one before. A job that fails and waits for its retry,
    /// becomes Unroutable or still runs changes nothing, and so does an operator's requeue or delete of the job; a requeued
    /// job that ends again records its new outcome. The outcome belongs to the name, so a job removed and added again
    /// with its name reads the earlier job's last outcome until one of its own occurrences records one. Where
    /// occurrences' jobs run at once, under
    /// <see cref="OverlapPolicy.Allow"/> or <see cref="OverlapPolicy.CancelPrevious"/>, the last outcome is the one
    /// recorded last, which can be an earlier occurrence's; <see cref="RecurringJobOutcome.OccurrenceId"/> says which.
    /// </remarks>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The last outcome; null while none is recorded, as before the first occurrence ends, and always on a store that
    /// keeps no occurrences.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is not a valid recurring job name.</exception>
    /// <exception cref="RecurringJobRejectedException">No job with the name is stored (<see cref="RecurringJobRejection.NotFound"/>).</exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<RecurringJobOutcome?> GetLastOutcomeAsync(string name, CancellationToken ct = default);
}
