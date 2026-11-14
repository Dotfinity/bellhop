using Bellhop.Events;
using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>
/// Creates, reads and cancels jobs. Inject it where application code enqueues or schedules work; it is registered by
/// <see cref="BellhopBuilder.AddClient"/> and by <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/>.
/// Bellhop has no static entry point: replace this interface with a test double to test code that uses it.
/// </summary>
/// <remarks>
/// <para>
/// The client works once the node is running, from the end of the host's start on. A call before then, or on a node
/// whose start failed, fails with <see cref="InvalidOperationException"/>, so no job is written to a store whose schema
/// the node has not accepted.
/// </para>
/// <para>
/// A job's type must be registered with AddJob or an assembly scan, or derive from a registered type that declares it
/// with [JsonDerivedType]; the job is then stored under that type's name. Its queue and priority come from the call's
/// <see cref="EnqueueOptions"/>, else the job type's fluent configuration, else its attributes, else the queue
/// <c>default</c> and priority 0.
/// </para>
/// <para>
/// A job created while an execution runs, by its handler, its middleware or code they await, records that job as its
/// parent and carries over the trace context its <see cref="JobContext"/> exposes. Once the job is stored, every
/// registered <see cref="IJobEvents"/> hears of it through OnEnqueued before the call returns.
/// </para>
/// <para>
/// A call with a unique key (<see cref="EnqueueOptions.UniqueKey"/>) creates no job while another job holding that key
/// is active: scheduled, enqueued, processing, awaiting, failed or unroutable, whatever its name or queue. The duplicate
/// policy decides what the call does instead: the call's <see cref="EnqueueOptions.DuplicatePolicy"/>, else the job
/// type's fluent configuration, else its [Unique] attribute, else <see cref="DuplicatePolicy.Ignore"/>. Under Ignore it
/// returns the active job's id with <see cref="EnqueueResult.WasDuplicate"/> set; under Error it throws
/// <see cref="DuplicateJobException"/>; under ReplaceSchedule a schedule call moves a scheduled holder's scheduledAt to
/// the requested time and changes nothing else, and otherwise behaves like Ignore. A call that creates no job raises no
/// OnEnqueued. The key is free again once its job has succeeded, been dead-lettered or been cancelled.
/// </para>
/// <para>
/// A call returns the job's id only once the store has stored the job. The client does not retry: a call that fails
/// because the store failed or did not answer in time may still have stored the job, and calling again can create a
/// second one unless the call has a unique key. Such a failure is logged and thrown to the caller.
/// </para>
/// </remarks>
public interface IJobClient
{
    /// <summary>Stores a job as enqueued, for a worker to run as soon as one is free.</summary>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="job">The job.</param>
    /// <param name="options">Settings for this job, or null for the job type's.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The new job's id; or, when an active job holds the call's unique key and nothing was created, that job's id with
    /// <see cref="EnqueueResult.WasDuplicate"/> set.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The queue or the unique key is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/> or
    /// <see cref="NewJob.MaxUniqueKeyLength"/>, or holds a control character or an unpaired surrogate, or the duplicate
    /// policy is not a defined value; nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a setting this version does not support, or a transaction on a store without
    /// transactional enqueue, or a unique key on a store that cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<EnqueueResult> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>
    /// Schedules a job for a point in time. It is stored as scheduled when that time is still in the future by the
    /// store's clock, and enqueued at once when it is not; either way its scheduledAt records <paramref name="at"/>.
    /// </summary>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="job">The job.</param>
    /// <param name="at">When it should run.</param>
    /// <param name="options">Settings for this job, or null for the job type's.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The new job's id; or, when an active job holds the call's unique key and nothing was created, that job's id with
    /// <see cref="EnqueueResult.WasDuplicate"/> set.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The queue or the unique key is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/> or
    /// <see cref="NewJob.MaxUniqueKeyLength"/>, or holds a control character or an unpaired surrogate, or the duplicate
    /// policy is not a defined value; nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a setting this version does not support, or a transaction on a store without
    /// transactional enqueue, or a unique key on a store that cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, DateTimeOffset at, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>
    /// Schedules a job to run after a delay from the store's current time, which becomes its scheduledAt. It is stored
    /// as scheduled when the delay is positive, and enqueued at once when it is zero or negative.
    /// </summary>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="job">The job.</param>
    /// <param name="delay">How long from the store's current time it should run.</param>
    /// <param name="options">Settings for this job, or null for the job type's.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The new job's id; or, when an active job holds the call's unique key and nothing was created, that job's id with
    /// <see cref="EnqueueResult.WasDuplicate"/> set.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The queue or the unique key is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/> or
    /// <see cref="NewJob.MaxUniqueKeyLength"/>, or holds a control character or an unpaired surrogate, or the duplicate
    /// policy is not a defined value; nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a setting this version does not support, or a transaction on a store without
    /// transactional enqueue, or a unique key on a store that cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The store's current time plus <paramref name="delay"/> is not a representable time; nothing was stored.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, TimeSpan delay, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>Reads a job.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The job as it is now, or null when no job has that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobInfo?> GetAsync(JobId jobId, CancellationToken ct = default);

    /// <summary>
    /// Cancels a job. A job that is scheduled, enqueued, awaiting, failed or unroutable is cancelled at once and never
    /// runs. For a processing job the request is recorded and its handler's cancellation token is signalled on the node
    /// running it, within that node's PollInterval; the job is then cancelled when the handler throws
    /// OperationCanceledException, or when its run would otherwise end in a retry, a timeout, a shutdown or a lost lease.
    /// A handler that returns normally still makes the job succeeded, and a failure that dead-letters it still does.
    /// </summary>
    /// <remarks>
    /// Cancelling a finished job, or one already cancelled or requested, changes nothing, so calling again is safe. A job
    /// this call cancels raises <see cref="IJobEvents.OnCancelled"/> on this node before the call returns; one cancelled
    /// later, once its run has ended, raises it on the node that ran it. Events are raised at most once: a call that
    /// throws because the store's answer was lost may still have cancelled the job, and a call made again then returns
    /// <see cref="JobState.Cancelled"/> without raising the event, since it cannot tell that cancel from an earlier one
    /// that did.
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The job's state after the call: <see cref="JobState.Cancelled"/> when it is cancelled, by this call or before;
    /// <see cref="JobState.Processing"/> when its cancellation is requested and its handler's outcome decides the rest;
    /// <see cref="JobState.Succeeded"/> or <see cref="JobState.DeadLettered"/> when it had already finished and nothing
    /// changed; null when no job has that id.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobState?> CancelAsync(JobId jobId, CancellationToken ct = default);
}
