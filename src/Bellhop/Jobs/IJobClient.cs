using Bellhop.Events;
using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>
/// Creates, reads, cancels, requeues and deletes jobs. Inject it where application code enqueues or schedules work; it
/// is registered by <see cref="BellhopBuilder.AddClient"/> and by
/// <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/>.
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
/// parent, unless it is a continuation, whose parent is the job it continues, or a batch continuation, which has none, and
/// carries over the trace context its
/// <see cref="JobContext"/> exposes. Once the job is stored, every
/// registered <see cref="IJobEvents"/> hears of it through OnEnqueued before the call returns, except for a job created
/// in the application's transaction (<see cref="EnqueueOptions.Transaction"/>), which raises none: Bellhop cannot see
/// whether that transaction commits.
/// </para>
/// <para>
/// With <see cref="EnqueueOptions.Transaction"/> set, EnqueueAsync and ScheduleAsync create the job inside the
/// application's open transaction, on a store whose capabilities include
/// <see cref="StoreCapabilities.TransactionalEnqueue"/> and that shares the transaction's database: the job exists, and
/// a worker can claim it, only once the application commits, and a rollback leaves nothing. Bellhop never commits,
/// rolls back or disposes the transaction.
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
/// Every job a call creates carries the tags of its <see cref="EnqueueOptions.Tags"/>, of its job type's
/// <see cref="Attributes.TagAttribute"/> and of every registered <see cref="IEnqueueMiddleware"/>, which runs for each job
/// before anything is stored and can also set its parameters. A tag that is not valid, or more than
/// <see cref="NewJob.MaxTagCount"/> distinct tags on one job, fails the call with <see cref="ArgumentException"/>, and an
/// exception the middleware throws fails it too; either way nothing is stored. Every job carries a correlation id: a job
/// created during an execution, a continuation and a chain step carry their parent's, and any other job one captured once
/// per call, from the registered <see cref="ICorrelationIdAccessor"/>, else the header
/// <see cref="BellhopOptions.CorrelationIdHeader"/> names, else the caller's current Activity's trace id, else a new
/// random id. An exception the accessor or the header reader throws fails the call, and nothing is stored.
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
    /// policy is not a defined value; or the store cannot write through <see cref="EnqueueOptions.Transaction"/>, which is
    /// not of the store's provider, has completed, is on a connection that is not open, or is on a connection to a database
    /// other than the store's. Nothing was stored, and the transaction is left usable.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a transaction on a store without
    /// transactional enqueue or under inline execution, which would run the job before the transaction commits, or a
    /// unique key on a store that cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<EnqueueResult> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>
    /// Stores several jobs as enqueued in one call: every job the call creates is stored, or none is. Each job is
    /// resolved, checked and serialized as <see cref="EnqueueAsync{TJob}"/> does one, and the first problem with any of
    /// them fails the call before anything is stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call reaches the store once, however many jobs it has, and the store writes all of them in one atomic step: no
    /// reader or worker sees some of them without the rest, and jobs of equal priority are claimed in the call's order. A
    /// store may limit how large one call can be (PostgreSQL takes at most 1 GB of payloads in one statement); a call past
    /// its limit fails whole and stores nothing, so split very large sets of jobs into several calls.
    /// A call that fails because the store failed or did not answer may still have stored all of the jobs, never only
    /// some; calling again can create them twice unless they have unique keys.
    /// </para>
    /// <para>
    /// A job whose unique key an active job holds is not created under <see cref="DuplicatePolicy.Ignore"/> or
    /// <see cref="DuplicatePolicy.ReplaceSchedule"/> (which, as nothing is scheduled, behaves as Ignore): its result is
    /// that job's id with <see cref="EnqueueResult.WasDuplicate"/> set, and the rest of the call is stored. When any such
    /// job's policy is <see cref="DuplicatePolicy.Error"/>, the call stores none of its jobs. Two jobs of one call may not
    /// have the same unique key, whatever the policy.
    /// </para>
    /// <para>
    /// Each job created raises OnEnqueued, in the call's order, once all of them are stored. Under Inline execution each
    /// job created runs before the call returns, in the call's order, as an enqueue's job does, unless it is deferred
    /// behind its concurrency key or held back by its rate limit.
    /// </para>
    /// </remarks>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="jobs">The jobs, in order; enumerated once.</param>
    /// <param name="options">
    /// Called once for each job, in order, for that job's settings, or null for the job type's; so each job can have
    /// its own unique key. Null for the job type's settings for every job.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// One result per job, in the call's order: the new job's id; or, when an active job holds the job's unique key and
    /// it was not created, that job's id with <see cref="EnqueueResult.WasDuplicate"/> set. An empty list for no jobs.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobs"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A job is null; two jobs have the same unique key; or, for a job, the queue or the unique key is blank, padded,
    /// longer than <see cref="NewJob.MaxQueueLength"/> or <see cref="NewJob.MaxUniqueKeyLength"/>, or holds a control
    /// character or an unpaired surrogate, or the duplicate policy is not a defined value. The message names the job's
    /// index where it is the call's own check. Nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">A job's type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the unique key of a job whose duplicate policy is <see cref="DuplicatePolicy.Error"/>; none
    /// of the call's jobs was stored, and nothing was changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// For a job, the options set a transaction, which a bulk enqueue cannot
    /// take yet, or a unique key on a store that cannot keep one. Nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write a job.</exception>
    /// <exception cref="JobPayloadTooLargeException">A serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<EnqueueResult>> EnqueueManyAsync<TJob>(
        IEnumerable<TJob> jobs, Func<TJob, EnqueueOptions?>? options = null, CancellationToken ct = default)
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
    /// policy is not a defined value; or the store cannot write through <see cref="EnqueueOptions.Transaction"/>, which is
    /// not of the store's provider, has completed, is on a connection that is not open, or is on a connection to a database
    /// other than the store's. Nothing was stored, and the transaction is left usable.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a transaction on a store without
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
    /// policy is not a defined value; or the store cannot write through <see cref="EnqueueOptions.Transaction"/>, which is
    /// not of the store's provider, has completed, is on a connection that is not open, or is on a connection to a database
    /// other than the store's. Nothing was stored, and the transaction is left usable.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a transaction on a store without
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
    /// Reads the result a job's last success stored, as a <typeparamref name="T"/>. A result job's result is stored in
    /// the same step that marks it succeeded, so it can be read on any node from the moment the job reads as succeeded.
    /// </summary>
    /// <remarks>
    /// A result is part of its job: it goes when the job is deleted or removed by retention, a requeue clears it, and the
    /// next success replaces it. A result larger than <see cref="BellhopOptions.ResultSizeLimit"/> is not stored; the job
    /// keeps only the mark that it was dropped, and this call says so.
    /// </remarks>
    /// <typeparam name="T">The type to read the result as: the job's TResult, or a type the serializer reads it as.</typeparam>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The result; null when the job returned null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="JobNotFoundException">No job has that id.</exception>
    /// <exception cref="JobNotFinishedException">
    /// The job has not succeeded: it is still running or waiting, or it was dead-lettered or cancelled. Wait for it with
    /// <see cref="WaitForCompletionAsync"/>.
    /// </exception>
    /// <exception cref="JobResultNotStoredException">
    /// The job succeeded but no result was stored: it was larger than <see cref="BellhopOptions.ResultSizeLimit"/> and was
    /// dropped (the exception gives its size and the limit), or the job's type returns none, its result could not be
    /// serialized, or it succeeded before results were stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The node is not running. The three exceptions above derive from it, so one catch takes every reason no result can
    /// be read.
    /// </exception>
    /// <exception cref="NotSupportedException">The store does not keep results (<see cref="StoreCapabilities.ResultStorage"/>).</exception>
    /// <exception cref="JobPayloadException">The serializer could not read the stored result as <typeparamref name="T"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<T?> GetResultAsync<T>(JobId jobId, CancellationToken ct = default);

    /// <summary>
    /// Waits for a job to finish: returns as soon as it is succeeded, dead-lettered or cancelled, or when the timeout
    /// passes, whichever comes first. A failed attempt that will be retried does not end the wait.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job that finishes on this node ends the wait at once. One that finishes on another node is seen at the next
    /// read of the store: the wait reads the job every <see cref="BellhopOptions.PollInterval"/>, sooner when the timeout
    /// is nearer, and once more when it passes. The timeout is measured on the node's <see cref="TimeProvider"/>.
    /// </para>
    /// <para>
    /// Tell a finish from a timeout by the returned job's <see cref="JobInfo.State"/>. On a node that runs jobs inline,
    /// an enqueued job has finished by the time EnqueueAsync returns, so the wait returns at once, unless it was deferred
    /// behind its concurrency key or held back by its rate limit, when it waits for the run that takes it.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="timeout">
    /// How long to wait: zero to read the job once, or <see cref="Timeout.InfiniteTimeSpan"/> to wait until it finishes.
    /// </param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>
    /// The job as read once it is <see cref="JobState.Succeeded"/>, <see cref="JobState.DeadLettered"/> or
    /// <see cref="JobState.Cancelled"/>; or, when the timeout passed first, as read then, in any other state. Null when no
    /// job has that id, at the start or because it was deleted while the call waited.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative and not <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobInfo?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>
    /// Cancels a job. A job that is scheduled, enqueued, awaiting, failed or unroutable is cancelled at once and never
    /// runs. For a processing job the request is recorded and its handler's cancellation token is signalled on the node
    /// running it, within that node's PollInterval; the job is then cancelled when the handler throws
    /// OperationCanceledException, or when its run would otherwise end in a retry, a timeout, a shutdown or a lost lease.
    /// A handler that returns normally still makes the job succeeded, and a failure that dead-letters it still does.
    /// Cancelling a job cancels every continuation awaiting it, and theirs, all the way down; each raises
    /// <see cref="IJobEvents.OnCancelled"/> on the node that cancelled the job, after the job's own.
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

    /// <summary>
    /// Requeues a finished job: a succeeded, dead-lettered or cancelled job is enqueued again under the same id, as a
    /// fresh start: its attempt number is zero, so its next run is attempt 1, and its cancellation request is cleared.
    /// Its history is kept, with the requeue after it. Only the job itself runs again; continuations cancelled with it
    /// stay cancelled.
    /// </summary>
    /// <remarks>
    /// Each call is one atomic step in the store. A call that throws because the store failed or did not answer may still
    /// have requeued the job; calling again then fails, because the job is no longer finished. Requeuing raises no
    /// <see cref="IJobEvents.OnEnqueued"/>, which reports created jobs.
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the job was requeued; false when no job has that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The job is not succeeded, dead-lettered or cancelled, or another active job holds its unique key; the job was left
    /// unchanged. Also thrown when the node is not running.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> RequeueAsync(JobId jobId, CancellationToken ct = default);

    /// <summary>
    /// Requeues the dead-lettered jobs that match a filter, by name, queue, tag and time range, each in its own atomic
    /// step, as <see cref="RequeueAsync"/> does one: at attempt zero with its cancellation request cleared. A job whose
    /// unique key another active job holds is skipped and left dead-lettered, as is a job that is no longer
    /// dead-lettered when its turn comes.
    /// </summary>
    /// <remarks>
    /// The steps are per job, not all-or-nothing, so a large set never holds one long transaction, and two calls with
    /// overlapping filters requeue each job once. When the store fails or <paramref name="ct"/> is cancelled part-way,
    /// the jobs already requeued stay requeued and the rest stay dead-lettered, and calling again requeues the rest. A
    /// store failure is thrown after a log entry with the counts so far.
    /// </remarks>
    /// <param name="filter">Which dead-lettered jobs to requeue; at least one criterion must be set.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many jobs were requeued and how many were skipped, and why.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="filter"/> sets no criterion, a name, queue or tag no store keeps, or a time range that ends before
    /// it starts; nothing was changed.
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DeadLetterRequeueResult> RequeueDeadLetteredAsync(DeadLetterFilter filter, CancellationToken ct = default);

    /// <summary>
    /// Deletes a job in any state but processing: the job is removed from the store with its history, parameters,
    /// captured logs and tags, it never runs again, and a unique key it held is free. The removal is logged with the
    /// job's id and name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A processing job is refused: cancel it first with <see cref="CancelAsync"/>, and delete it once it has left
    /// processing. Deleting is one atomic step in the store, so a job deleted before a worker claims it never runs, and
    /// one claimed first is refused. Calling again is safe: it then finds no job.
    /// </para>
    /// <para>
    /// In that step every continuation awaiting the job is cancelled, and theirs, all the way down, so none waits for a job
    /// that is gone; each raises <see cref="IJobEvents.OnCancelled"/> on this node after the call's own log. Deleting a
    /// member of a batch counts as a member that finished without succeeding: once every other member has finished, the
    /// batch is completed, and its OnBatchCompleted continuations are enqueued.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the job was deleted; false when no job has that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The job is processing and was left unchanged; the message says to cancel it first. Also thrown when the node is
    /// not running.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> DeleteAsync(JobId jobId, CancellationToken ct = default);

    /// <summary>
    /// Adds a job as a continuation of a parent job: it is stored awaiting, with the parent as its parent id, and no
    /// worker runs it until the parent's outcome enqueues it. When the parent succeeds, an OnSuccess or OnCompletion
    /// continuation is enqueued and an OnFailure one is cancelled; when the parent is dead-lettered, an OnFailure or
    /// OnCompletion one is enqueued and an OnSuccess one keeps awaiting, since the parent can be requeued and succeed; when
    /// the parent is cancelled, every continuation is cancelled. A failed attempt that will be retried resolves nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A continuation added to a parent that has already succeeded, been dead-lettered or been cancelled is resolved at
    /// once, as if the parent had just finished, so it never waits for an outcome that has already happened. The decision
    /// and the write are one atomic step in the store against the parent's own outcome, on any node.
    /// </para>
    /// <para>
    /// A continuation's parent is the job it continues, also when a handler adds it; it carries the running job's trace
    /// context as any job created during an execution does. Every registered <see cref="IJobEvents"/> hears of it through
    /// OnEnqueued once it is stored, whatever its state, and through OnCancelled also when it is stored cancelled. A
    /// continuation enqueued or cancelled later by its parent's outcome raises no OnEnqueued again; one cancelled raises
    /// OnCancelled on the node that made the parent's transition.
    /// </para>
    /// <para>
    /// Settings, the unique key and the duplicate policy come as for <see cref="EnqueueAsync{TJob}"/>. A continuation has
    /// no time, so <see cref="DuplicatePolicy.ReplaceSchedule"/> behaves as <see cref="DuplicatePolicy.Ignore"/>. Under
    /// Inline execution a continuation stored enqueued, as its parent has already finished, runs before the call returns;
    /// one stored awaiting runs when its parent's inline run releases it.
    /// </para>
    /// </remarks>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="parentId">The id of the job to continue.</param>
    /// <param name="job">The job.</param>
    /// <param name="condition">Which outcome of the parent releases it.</param>
    /// <param name="options">Settings for this job, or null for the job type's.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The new job's id; or, when an active job holds the call's unique key and nothing was created, that job's id with
    /// <see cref="EnqueueResult.WasDuplicate"/> set.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="parentId"/> or <paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="condition"/> is not <see cref="ContinuationCondition.OnSuccess"/>,
    /// <see cref="ContinuationCondition.OnFailure"/> or <see cref="ContinuationCondition.OnCompletion"/>; nothing was stored.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The queue or the unique key is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/> or
    /// <see cref="NewJob.MaxUniqueKeyLength"/>, or holds a control character or an unpaired surrogate, or the duplicate
    /// policy is not a defined value; nothing was stored.
    /// </exception>
    /// <exception cref="ParentJobNotFoundException">
    /// No stored job has <paramref name="parentId"/>: none ever had it, or it was deleted or removed by retention; nothing
    /// was stored. The message names the id.
    /// </exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the call's unique key and the duplicate policy is <see cref="DuplicatePolicy.Error"/>; nothing
    /// was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="options"/> sets a transaction, or a unique key on a
    /// store that cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write the job.</exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<EnqueueResult> ContinueWithAsync<TJob>(
        JobId parentId, TJob job, ContinuationCondition condition, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull;

    /// <summary>
    /// Creates a chain of jobs in one atomic step in the store: the first is enqueued, and each later one is an
    /// OnSuccess continuation of the one before it, so each runs once the one before it has succeeded. Either the whole
    /// chain is stored or none of it, and no worker claims the first job before the rest is stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A step that is dead-lettered leaves the rest of the chain awaiting: requeuing it, and its success, carry the chain
    /// on. A step that is cancelled cancels the rest of the chain.
    /// </para>
    /// <para>
    /// Each step's settings come from its <see cref="ChainStep.Options"/> as for <see cref="EnqueueAsync{TJob}"/>. A step
    /// whose unique key an active job holds, the chain's earlier steps included, makes the call fail with
    /// <see cref="DuplicateJobException"/> under <see cref="DuplicatePolicy.Error"/>, storing no step. Under any other
    /// policy that step is not created, its result is the holder's id with <see cref="EnqueueResult.WasDuplicate"/> set, and
    /// the next step continues the holder instead, so the chain still runs in order behind the same work.
    /// </para>
    /// <para>
    /// The first step's parent is the running job when a handler creates the chain, and each later step's parent is the
    /// step before it; every step carries the running job's trace context. Every registered <see cref="IJobEvents"/> hears
    /// of each step created through OnEnqueued. Under Inline execution the first step runs before the call returns, as an
    /// enqueue's job does, and so does each step it releases, in chain order.
    /// </para>
    /// </remarks>
    /// <param name="steps">The jobs in chain order, at least one.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>One result for each step, in order: its new id, or the holder's id for a step not created as a duplicate.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="steps"/> or a step is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="steps"/> is empty, or a step's queue, unique key or duplicate policy is not valid as for
    /// <see cref="EnqueueAsync{TJob}"/>; nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">A step's job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds a step's unique key and that step's duplicate policy is <see cref="DuplicatePolicy.Error"/>;
    /// no step was created and nothing was changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A step's options set a transaction, or a unique key on a store that
    /// cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write a step's job.</exception>
    /// <exception cref="JobPayloadTooLargeException">A step's serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<EnqueueResult>> ChainAsync(IReadOnlyList<ChainStep> steps, CancellationToken ct = default);

    /// <summary>
    /// Creates a named batch in one atomic step in the store: its jobs are enqueued as its members, and its batch
    /// continuations are stored awaiting the batch's outcome. Either the whole batch is stored or none of it, and no
    /// worker claims a member before every job of the batch is stored. A batch is complete once created: no job can be
    /// added to it later, and no continuation either.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The batch is <see cref="BatchState.Open"/> until every member has finished. It is then
    /// <see cref="BatchState.Succeeded"/> when every member succeeded, and <see cref="BatchState.Completed"/> when one was
    /// dead-lettered, cancelled or deleted; a completed batch becomes succeeded once its other members are requeued and
    /// succeed, and a succeeded batch never moves again. When the batch succeeds, every awaiting continuation is enqueued;
    /// when it completes, every OnBatchCompleted continuation is enqueued, and an OnBatchSucceeded one keeps awaiting,
    /// since the batch can still succeed; an operator can cancel it. Each continuation is enqueued at most once.
    /// </para>
    /// <para>
    /// Each job's settings come from its options as for <see cref="EnqueueAsync{TJob}"/>. A job of the batch has no time,
    /// so <see cref="DuplicatePolicy.ReplaceSchedule"/> behaves as <see cref="DuplicatePolicy.Ignore"/>. A job whose unique
    /// key an active job holds, the batch's earlier jobs included, makes the call fail with
    /// <see cref="DuplicateJobException"/> under <see cref="DuplicatePolicy.Error"/>, storing nothing. Under any other
    /// policy that job is not created and is no member: its result is the holder's id with
    /// <see cref="EnqueueResult.WasDuplicate"/> set, and the batch waits only for the members it created. When no member is
    /// created, the batch is stored succeeded, and its continuations enqueued, at once.
    /// </para>
    /// <para>
    /// A member's parent is the running job when a handler creates the batch; a batch continuation has no parent, since it
    /// continues the batch. Every job carries the running job's trace context, and a member's
    /// <see cref="JobContext.BatchId"/> gives the batch's id. Every registered <see cref="IJobEvents"/> hears of each job
    /// created through OnEnqueued; a continuation enqueued later by the batch's outcome raises none. Under Inline execution
    /// the members run before the call returns, in the call's order, and then the batch continuations their outcomes
    /// release.
    /// </para>
    /// <para>
    /// Retention keeps the members of an open or completed batch. Once the batch is completed or succeeded and every member
    /// still stored has been finished for longer than its state's retention, the batch is removed with those members, and
    /// its continuations that still await it are cancelled.
    /// </para>
    /// </remarks>
    /// <param name="name">
    /// The batch's name, a label other batches may share: 1 to <see cref="BatchInfo.MaxNameLength"/> characters with no
    /// control character and no white space at either end.
    /// </param>
    /// <param name="jobs">The member jobs, at least one.</param>
    /// <param name="continuations">
    /// The batch continuations, each <see cref="ContinuationCondition.OnBatchSucceeded"/> or
    /// <see cref="ContinuationCondition.OnBatchCompleted"/>; null or empty for none.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The batch's id, and one result for each job and each continuation, in order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/>, <paramref name="jobs"/>, a job or a continuation is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A continuation's condition is not OnBatchSucceeded or OnBatchCompleted; nothing was stored.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is not a valid batch name, <paramref name="jobs"/> is empty, or a job's queue, unique key or
    /// duplicate policy is not valid as for <see cref="EnqueueAsync{TJob}"/>; nothing was stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">A job type is not registered, or the node is not running.</exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds a job's unique key and that job's duplicate policy is <see cref="DuplicatePolicy.Error"/>;
    /// nothing was created or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A job's options set a transaction, or a unique key on a store that
    /// cannot keep one; nothing was stored.
    /// </exception>
    /// <exception cref="JobPayloadException">The serializer could not write a job.</exception>
    /// <exception cref="JobPayloadTooLargeException">A serialized job is larger than <see cref="BellhopOptions.PayloadHardLimit"/>; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<BatchResult> CreateBatchAsync(
        string name, IReadOnlyList<BatchJob> jobs, IReadOnlyList<BatchContinuation>? continuations = null, CancellationToken ct = default);

    /// <summary>Reads a batch: its name, state, members' count and creation time.</summary>
    /// <param name="batchId">The batch's id, as <see cref="CreateBatchAsync"/> returned it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The batch as it is now, or null when no batch has that id, also once retention has removed it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="batchId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct = default);
}
