using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Throttling;

namespace Bellhop.Storage;

/// <summary>
/// The contract every Bellhop store implements, and the only way the engine, the client and the dashboard reach
/// stored state. It includes the secondary index, <see cref="IJobIndex"/>, so a store implements this one interface.
/// </summary>
/// <remarks>
/// <para>
/// Every member is asynchronous and takes a <see cref="CancellationToken"/> last. Each member's documentation states
/// what it reads and changes, what it returns and what it does when it fails.
/// </para>
/// <para>
/// Unless a member says otherwise, a call makes its whole change or none, and calls from several threads or nodes at
/// once are safe. A store that cannot be reached throws its own exception and the caller decides whether to retry. A
/// call cancelled before it starts throws <see cref="OperationCanceledException"/> and changes nothing; one that fails
/// or is cancelled after it started may have made its change.
/// </para>
/// <para>
/// Every change of a job's state is recorded in its history (<see cref="GetJobHistoryAsync"/>) in the same atomic step
/// as the change, with the store's time, the node that made it and the reason each member names. A node is identified
/// by the id Bellhop gives it: 1 to <see cref="JobTransition.MaxNodeLength"/> characters with no control character.
/// </para>
/// <para>
/// A continuation (<see cref="CreateContinuationAsync"/>, <see cref="CreateChainAsync"/>) is resolved in the same atomic
/// step as its parent's outcome, by every member that makes a job succeeded, dead-lettered or cancelled. While it is
/// <see cref="JobState.Awaiting"/>: when its parent succeeds, an OnSuccess or OnCompletion continuation is enqueued with
/// reason <see cref="JobTransitionReason.ParentSucceeded"/>, and an OnFailure one is cancelled with reason
/// <see cref="JobTransitionReason.ConditionNotMet"/>; when its parent is dead-lettered, an OnFailure or OnCompletion one is
/// enqueued with reason <see cref="JobTransitionReason.ParentDeadLettered"/>, and an OnSuccess one keeps awaiting, since the
/// parent can be requeued and succeed; when its parent is cancelled, it is cancelled with reason
/// <see cref="JobTransitionReason.ParentCancelled"/>, whatever its condition. A cancelled continuation's own awaiting
/// continuations are cancelled in that same step, with reason ParentCancelled, all the way down. A continuation that no
/// longer awaits is never moved by its parent again, so a requeued parent releases nothing a second time. When a parent is
/// deleted (<see cref="DeleteJobAsync"/>) or removed by retention (<see cref="RemoveExpiredJobsAsync"/>, or with its batch
/// by <see cref="RemoveExpiredBatchesAsync"/>), its awaiting continuations are cancelled in that step with reason
/// <see cref="JobTransitionReason.ParentRemoved"/>, and those below them with reason ParentCancelled.
/// </para>
/// <para>
/// A batch (<see cref="CreateBatchAsync"/>) is moved in the same atomic step as every write that makes one of its members
/// succeeded, dead-lettered or cancelled, or deletes one. A member is a job whose <see cref="JobInfo.BatchId"/> is set and
/// whose <see cref="JobInfo.ContinuationCondition"/> is null; a batch continuation carries its batch's id with the
/// condition <see cref="ContinuationCondition.OnBatchSucceeded"/> or <see cref="ContinuationCondition.OnBatchCompleted"/>,
/// and no parent id. While the batch is <see cref="BatchState.Open"/>, once no stored member is unfinished, it becomes
/// <see cref="BatchState.Succeeded"/> when every member it was created with has succeeded, and
/// <see cref="BatchState.Completed"/> otherwise: a deleted member counts as finished and not succeeded. A completed batch
/// becomes succeeded once every member it was created with has succeeded, after requeues; succeeded is final. When the
/// batch succeeds, every awaiting batch continuation is enqueued with reason <see cref="JobTransitionReason.BatchSucceeded"/>;
/// when it completes, every awaiting OnBatchCompleted one is enqueued with reason
/// <see cref="JobTransitionReason.BatchCompleted"/>, and an OnBatchSucceeded one keeps awaiting. A batch continuation that
/// no longer awaits is never moved by its batch again. The write reports the batches it moved and the continuations they
/// released in its <see cref="ResolvedContinuations"/>.
/// </para>
/// <para>
/// Every member that creates a job (<see cref="CreateJobAsync"/>, <see cref="CreateJobInTransactionAsync"/>,
/// <see cref="CreateJobsAsync"/>, <see cref="CreateContinuationAsync"/>, <see cref="CreateChainAsync"/>,
/// <see cref="CreateBatchAsync"/>, and <see cref="CreateOccurrenceAsync"/> and <see cref="StartWaitingOccurrencesAsync"/>
/// for an occurrence's job) stores the job's <see cref="NewJob.Tags"/>, <see cref="NewJob.CorrelationId"/> and
/// <see cref="NewJob.Parameters"/> with it, and in the same atomic step files the job in the secondary index under
/// <see cref="IJobIndex.TagIndex"/> once for each tag, the tag as the value, and under
/// <see cref="IJobIndex.CorrelationIdIndex"/> once with its correlation id when it has one. A job not created, such as a
/// duplicate of an active job's unique key, gets no entry. A waiting occurrence keeps its job's tags, correlation id and
/// parameters until the job is created. A continuation, and a chain step after the first, is stored with the correlation
/// id of the job it continues, read in the same atomic step, and with <see cref="NewJob.CorrelationId"/> only when that
/// job has none. Nothing changes a job's correlation id once it is stored, and a requeue keeps its tags, correlation id
/// and entries; only <see cref="AddJobTagAsync"/> adds a tag. <see cref="GetJobAsync"/> returns them as
/// <see cref="JobInfo.Tags"/>, <see cref="JobInfo.CorrelationId"/> and <see cref="JobInfo.Parameters"/>.
/// </para>
/// <para>
/// A job also carries its captured log (<see cref="AppendJobLogAsync"/>, <see cref="GetJobLogAsync"/>), one log across
/// all of its attempts, and the latest progress its handler reported (<see cref="SetJobProgressAsync"/>,
/// <see cref="JobInfo.Progress"/>). A job starts with neither; a requeue keeps both, and they go only with the job, when
/// it is deleted or removed by retention, also with its batch.
/// </para>
/// <para>
/// A store is bound to one namespace when it is created, the node's (<see cref="BellhopOptions.Namespace"/>), and every
/// member works within that namespace. The jobs it creates are the namespace's, and its claims, reads, writes, lists,
/// counts and sweeps reach only the namespace's jobs, batches, continuations, secondary index entries, recurring jobs
/// with their occurrences, outcomes and misses, node records (with those that record none,
/// <see cref="GetNodesAsync"/>), dashboard API keys (<see cref="CreateApiKeyAsync"/>) and dashboard launches
/// (<see cref="RecordLaunchAsync"/>). Unique keys are held per namespace. Another namespace's job or batch id is
/// answered exactly as an id that was never created, and a continuation of another namespace's job has an unknown
/// parent; job and batch ids are unique across the whole store, so one never names jobs of two namespaces. Every namespace shares, by name: the queue pauses and concurrency limits,
/// the maintenance pause, the throttles with their recorded starts (a limit or a Max counts the jobs of every
/// namespace), the notification lease, rules and deliveries, and the news that ends <see cref="WaitForWorkAsync"/>,
/// which may then be another namespace's. Recurring job names are unique across the whole store: a name one namespace
/// holds is not another's to add (<see cref="AddRecurringJobAsync"/>). A store that keeps namespaces reports
/// <see cref="StoreCapabilities.Namespaces"/>; any other keeps only the default one,
/// <see cref="StoreNamespace.Default"/>.
/// </para>
/// </remarks>
// Bellhop.Redis's RedisNotifyingJobStore wakes nodes from each write's result: a member that comes to move jobs into
// Enqueued, or to change what may admit claims, must be added to its publishes too, or those jobs wait for a poll.
public interface IJobStore : IJobIndex
{
    /// <summary>
    /// Reads the store's clock: the time against which due times, claims and lease expiry are decided, rather than
    /// a node's clock. Changes nothing.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The store's current time, with a zero offset.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct);

    /// <summary>
    /// Reads the stored schema version, with the version this store expects and where its migration script is.
    /// Changes nothing, and works on a store that has no Bellhop schema yet, which reports version 0.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The schema versions.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<StoreSchema> GetSchemaAsync(CancellationToken ct);

    /// <summary>
    /// Applies the embedded migrations from the stored schema version up to the expected one, in order, while holding
    /// the store's migration lock. It never migrates past the expected version, and changes nothing when the stored
    /// version is the expected one or newer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call first waits for the migration lock, a lock native to the store, and then reads the stored version again
    /// and applies only the migrations still missing. So when several nodes start at once, only the one holding the
    /// lock applies migrations, and the others find the schema current and apply nothing. The wait has no limit of its
    /// own: it ends when the lock is free or <paramref name="ct"/> is cancelled.
    /// </para>
    /// <para>
    /// The call releases the lock before it returns or throws, also when it is cancelled. A lock still held by a process
    /// that ended is freed by the store, so a node that dies while migrating does not leave the others waiting.
    /// </para>
    /// <para>
    /// Applying a migration that is already applied leaves the schema unchanged. A migration that fails throws; the
    /// migrations applied before it stay applied, the stored version says how far the store got, and the next call
    /// applies the rest.
    /// </para>
    /// </remarks>
    /// <param name="ct">Cancels the call, including its wait for the lock.</param>
    /// <returns>The migrations this call applied, in order; empty when none was needed, also when another node applied them first.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct);

    /// <summary>
    /// Reads which optional capabilities the store has. Changes nothing. Bellhop reads it before it relies on one, so
    /// the answer, not the store's type, decides; it must not change while the store is in use.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The store's capabilities; <see cref="StoreCapabilities.None"/> when it has none.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct);

    /// <summary>
    /// Stores a new job and gives it a new id. Reads the store's clock once and changes nothing but the new job, whose
    /// history it starts with one transition to the state it was stored in, reason <see cref="JobTransitionReason.Created"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The job keeps the request's parent id, traceparent, tracestate, max attempts, retry delays, timeout, concurrency
    /// key, rate-limit key, LongRunning flag, tags, correlation id and parameters exactly as given, and its tags and
    /// correlation id are indexed in the same step, as the interface's remarks say. A store that drops the timeout runs every job under the 5-minute default.
    /// </para>
    /// <para>
    /// Without a time or a delay the job is stored <see cref="JobState.Enqueued"/>, with no scheduledAt. With one, the
    /// requested time is <see cref="NewJob.ScheduledAt"/>, or the store's current time plus <see cref="NewJob.Delay"/>,
    /// and it is recorded as scheduledAt. The job is stored <see cref="JobState.Scheduled"/> when that time is later than
    /// the store's current time, and <see cref="JobState.Enqueued"/> at once when it is not. The decision and the write
    /// are one atomic step against the store's clock, never the caller's.
    /// </para>
    /// <para>
    /// A job with a <see cref="NewJob.UniqueKey"/> is stored only when no active job holds that key: none that is
    /// <see cref="JobState.Scheduled"/>, <see cref="JobState.Enqueued"/>, <see cref="JobState.Processing"/>,
    /// <see cref="JobState.Awaiting"/>, <see cref="JobState.Failed"/> or <see cref="JobState.Unroutable"/> in the store's
    /// namespace, whatever its name or queue. Keys are compared ordinally. When one does, the call stores nothing and
    /// returns that job's id as <see cref="JobCreationOutcome.Duplicate"/>, leaving the job as it was, whatever the
    /// policy; the caller fails the call under <see cref="DuplicatePolicy.Error"/>. The one exception: under
    /// <see cref="DuplicatePolicy.ReplaceSchedule"/>,
    /// a job with a time or a delay whose key a <see cref="JobState.Scheduled"/> job holds moves that job's scheduledAt to
    /// the requested time, past or future, and changes nothing else, so it stays scheduled until it is promoted; the call
    /// returns its id as <see cref="JobCreationOutcome.Rescheduled"/> and records no transition, as the state does not
    /// change. A job created under a key once its holder is <see cref="JobState.Succeeded"/>,
    /// <see cref="JobState.DeadLettered"/> or <see cref="JobState.Cancelled"/>, or deleted, is stored as usual.
    /// </para>
    /// <para>
    /// Calls from several threads or nodes at once each store their own job under an id no other job has, and the check
    /// of the key and the write are one atomic step against every other call, so the store never holds two active jobs
    /// with one key. A call whose outcome is unknown, such as one that timed out, may have stored the job; repeating it
    /// can store a second one unless the job has a unique key.
    /// </para>
    /// <para>
    /// A store that cannot keep something the job asks for throws <see cref="NotSupportedException"/> and stores nothing.
    /// </para>
    /// </remarks>
    /// <param name="job">The job to store.</param>
    /// <param name="node">The id of the node that creates it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the job is stored, its id as <see cref="JobCreationOutcome.Created"/>; otherwise the id of the active job that
    /// holds its unique key, and what the call did to it.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The store's current time plus the delay is not a representable time.</exception>
    /// <exception cref="NotSupportedException">The store cannot keep something the job asks for; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct);

    /// <summary>Reads one job. Changes nothing.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The job, or null when the store has no job with that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Moves due jobs to <see cref="JobState.Enqueued"/>: <see cref="JobState.Scheduled"/> jobs whose scheduledAt, and
    /// <see cref="JobState.Failed"/> jobs whose retryAt, is not later than the store's current time. Reads the store's
    /// clock once; changes only the state and retryAt of the jobs it moves, and records each move with reason
    /// <see cref="JobTransitionReason.Promoted"/>.
    /// </summary>
    /// <remarks>
    /// The earliest due jobs move first. Each job moves in one atomic step that first checks it is still in the state
    /// it was found in, so callers on any number of nodes at once move each due job exactly once and never copy it; no
    /// caller has to be chosen to promote. A call that fails or is cancelled after it started may have moved some jobs.
    /// <para>
    /// In the same call, against the same reading of its clock, the store reports how soon the next job falls due: the
    /// earliest scheduledAt of a Scheduled job, or retryAt of a Failed job, of its namespace that is later than that
    /// time and not later than that time plus <paramref name="lookAhead"/>. The caller can wait that long without
    /// comparing its own clock with the store's. The look-ahead bounds how far the store reads: its indexes of due times
    /// do not lead with the namespace, so an unbounded read could pass every other namespace's future jobs. The time
    /// plus <paramref name="lookAhead"/> is capped at the latest time the store represents. It is a hint for pacing: a
    /// job another call is writing at the same moment may be missed, and the caller's next call finds it.
    /// </para>
    /// </remarks>
    /// <param name="maxCount">The most jobs to move, at least 1.</param>
    /// <param name="lookAhead">How far past its time the store looks for the next due job; greater than zero.</param>
    /// <param name="node">The id of the node that promotes them.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The ids of the jobs this call moved, the earliest due first; fewer than <paramref name="maxCount"/>, possibly none,
    /// when no more were due. With them, how long after the store's time the next job falls due, or null when none falls
    /// due within <paramref name="lookAhead"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxCount"/> is less than 1, or <paramref name="lookAhead"/> is zero or negative.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct);

    /// <summary>
    /// Claims the next <see cref="JobState.Enqueued"/> job in one of the claim's queues whose name is one of the claim's
    /// names, for the claiming node. Reads the store's clock once. The job becomes <see cref="JobState.Processing"/> with
    /// the node as its lease owner, a new lease token, its attempt number increased by one and its lease ending at the
    /// store's time plus <see cref="JobClaim.LeaseDuration"/>; the move is recorded with reason
    /// <see cref="JobTransitionReason.Claimed"/>. Nothing else changes. The job returned carries everything the job
    /// holds, its parameters included.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing is claimed while the maintenance pause is on (<see cref="SetMaintenanceAsync"/>). The queues are searched in
    /// the claim's order, skipping a queue that is paused or already has as many jobs processing, across all nodes, as its
    /// concurrency limit (<see cref="SetQueuePausedAsync"/>, <see cref="SetQueueConcurrencyLimitAsync"/>). Within a queue
    /// the job with the highest <see cref="JobInfo.Priority"/> is claimed first and, among equal priorities, the one that
    /// entered <see cref="JobState.Enqueued"/> first: a job that enters it again, such as a promoted retry, goes behind
    /// the jobs already waiting. A job whose name is not one of the claim's is skipped, so it never holds back the jobs
    /// behind it. These conditions are read in the same atomic step as the claim.
    /// </para>
    /// <para>
    /// The throttles skip a job in the same way, leaving it as it is (state, attempt and retryAt) and claiming the next
    /// one: a job with a <see cref="JobInfo.ConcurrencyKey"/> while as many <see cref="JobState.Processing"/> jobs with
    /// that key, on any node and in any queue, as the key's Max (<see cref="SetConcurrencyKeyMaxAsync"/>; 1 when none is
    /// set); a job with a <see cref="JobInfo.RateLimitKey"/> that has a rate limit (<see cref="SetRateLimitAsync"/>)
    /// while as many starts with that key as the limit lie in the current window; and a
    /// <see cref="JobInfo.IsLongRunning"/> job, when the claim has a <see cref="JobClaim.LongRunningLimit"/>, while that
    /// many LongRunning jobs are processing with the claiming node as their lease owner. A job whose lease has run out
    /// still counts until lease recovery moves it. Each start is the claim of a job whose rate-limit key has a rate
    /// limit, a retry's and a recovered job's included, recorded at the store's time of the claim in the same atomic
    /// step. A fixed window starts at a whole multiple of its length after the Unix epoch, and a sliding one is the
    /// window's length up to the claim, both by the store's clock. A store keeps at least each key's latest Limit starts.
    /// </para>
    /// <para>
    /// The check and the claim are one atomic step, so callers on any number of nodes at once never claim the same job:
    /// a job has one lease owner at a time. A store never issues the same lease token twice, so a token identifies one
    /// claim. A call whose outcome is unknown may have claimed a job that no caller runs; its lease then ends without
    /// renewals.
    /// </para>
    /// </remarks>
    /// <param name="claim">What the node can run, and the lease it takes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The claimed job with its lease token, or null when no job matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="claim"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct);

    /// <summary>
    /// Renews the lease of a <see cref="JobState.Processing"/> job held under the given lease token: the lease ends at
    /// the store's time plus <paramref name="leaseDuration"/>, or stays where it was if that is later. Reads the store's
    /// clock once, changes nothing else, and records no transition, because the state does not change.
    /// </summary>
    /// <remarks>
    /// A lease that has already ended is still renewed while the job is processing under the same token: only another
    /// claim or a change of state ends a run's hold on its job.
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim being renewed.</param>
    /// <param name="leaseDuration">How long the lease lasts from now, by the store's clock.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// When the lease now ends, by the store's clock; null, with nothing changed, when the job is unknown, not
    /// processing, or held under another token.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct);

    /// <summary>
    /// Marks a <see cref="JobState.Processing"/> job held under the given lease token <see cref="JobState.Succeeded"/>,
    /// ends its lease, stores the run's parameters when given, and records the move with reason
    /// <see cref="JobTransitionReason.Succeeded"/>. Reads the store's clock once. Resolves the job's awaiting
    /// continuations in the same atomic step, as the interface's remarks say.
    /// </summary>
    /// <remarks>A call whose outcome is unknown may have marked the job; repeating it then returns null.</remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run succeeded.</param>
    /// <param name="node">The id of the node that ran it.</param>
    /// <param name="parameters">
    /// The job's parameters as the run left them, which replace the stored ones in the same atomic step; null leaves the
    /// stored ones as they are. Each key is 1 to <see cref="JobParameters.MaxKeyLength"/> characters with no control
    /// character and no white space at either end, and each value is a JSON document that is not empty or white space.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the job is marked, the continuations the call resolved, possibly none; null, with nothing changed, when it is
    /// unknown, not processing, or held under another token.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="parameters"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or a parameter's key or value is not one every store can keep.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct);

    /// <summary>
    /// Ends the failed attempt of a <see cref="JobState.Processing"/> job held under the given lease token. With a retry
    /// delay the job becomes <see cref="JobState.Failed"/> with retryAt at the store's time plus that delay, which
    /// <see cref="PromoteDueJobsAsync"/> later enqueues; without one it becomes <see cref="JobState.DeadLettered"/> with
    /// no retryAt and is never claimed again. Either way its lease ends, its attempt number stays, the run's parameters
    /// are stored when given, and the move is recorded with the reason given and the failure. Reads the store's clock once.
    /// A job dead-lettered resolves its awaiting continuations in the same atomic step, as the interface's remarks say; a
    /// retry resolves none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The failure is stored on the recorded transition, so every failed attempt of a job keeps its own exception and
    /// node, and a later attempt never overwrites an earlier one. A call whose outcome is unknown may have marked the
    /// job; repeating it then returns null.
    /// </para>
    /// <para>
    /// A job whose cancellation was requested (<see cref="CancelJobAsync"/>) is never retried or dead-lettered for its
    /// timeout: a call with a retry delay, or with reason <see cref="JobTransitionReason.Timeout"/>, is refused for it,
    /// and the caller marks it cancelled instead (<see cref="MarkJobCancelledAsync"/>). Dead-lettering it for any other
    /// reason is not refused.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose attempt failed.</param>
    /// <param name="node">The id of the node that ran the attempt.</param>
    /// <param name="failure">The exception the attempt failed with.</param>
    /// <param name="retryDelay">How long after the store's time the job is due again; null to dead-letter it.</param>
    /// <param name="reason">
    /// Why the job moved: <see cref="JobTransitionReason.Failed"/> for a retry, or the reason it was dead-lettered:
    /// <see cref="JobTransitionReason.AttemptsExhausted"/>, <see cref="JobTransitionReason.RetryDeclined"/>,
    /// <see cref="JobTransitionReason.PermanentFailure"/> or <see cref="JobTransitionReason.InlineFailure"/>; or
    /// <see cref="JobTransitionReason.Timeout"/> for an attempt that timed out, whether it is retried or dead-lettered.
    /// </param>
    /// <param name="parameters">
    /// The job's parameters as the run left them, which replace the stored ones in the same atomic step; null leaves the
    /// stored ones as they are. The rules are those of <see cref="MarkJobSucceededAsync"/>.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the job is marked, the continuations the call resolved, none for a retry; null, with nothing changed, when it
    /// is unknown, not processing, held under another token, or its cancellation was requested and the call would retry
    /// it or end it for its timeout.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="retryDelay"/> or <paramref name="parameters"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or a parameter's key or value is not one every store can keep.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="retryDelay"/> is negative or puts retryAt past the latest representable time, or
    /// <paramref name="reason"/> is not one that ends a failed attempt.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct);

    /// <summary>Reads a job's history: every change of its state, oldest first. Changes nothing.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The transitions, or null when the store has no job with that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Takes back the <see cref="JobState.Processing"/> jobs whose lease ended before the store's current time, whose
    /// runs are taken to be lost. A job whose attempt number is below its <see cref="JobInfo.MaxAttempts"/> returns to
    /// <see cref="JobState.Enqueued"/>, or becomes <see cref="JobState.Cancelled"/> when its cancellation was requested;
    /// one that has reached it becomes <see cref="JobState.DeadLettered"/>. A cancelled or dead-lettered job is never
    /// claimed again. Either way its lease ends, its attempt number stays, and the move is recorded with reason
    /// <see cref="JobTransitionReason.Interrupted"/>, the given node and no failure. A job dead-lettered or cancelled
    /// resolves its awaiting continuations in the step that moves it, as the interface's remarks say. Reads the store's
    /// clock once and changes nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A lease that ends exactly at the store's current time has not passed yet, so a job is never taken back while its
    /// lease lasts, however long it has been running. The maintenance pause and queue pauses do not stop it: they stop
    /// claims, and a job taken back waits behind the jobs of its priority already enqueued.
    /// </para>
    /// <para>
    /// The jobs whose lease ended first move first. Each job moves in one atomic step that first checks it is still
    /// processing under the same expired lease, so callers on any number of nodes at once take each job back once, and a
    /// claim, renewal or completion made before that step keeps the job from moving. A call that fails or is cancelled
    /// after it started may have moved some jobs; calling again moves the rest.
    /// </para>
    /// </remarks>
    /// <param name="maxCount">The most jobs to move, at least 1.</param>
    /// <param name="node">The id of the node that takes them back.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The jobs this call moved, as it left them, fewer than <paramref name="maxCount"/>, possibly none, when no more had
    /// expired; and the continuations their outcomes resolved.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct);

    /// <summary>
    /// Hands back a <see cref="JobState.Processing"/> job held under the given lease token because its node is shutting
    /// down: the job returns to <see cref="JobState.Enqueued"/>, its lease ends, its attempt number goes back down by one
    /// so the interrupted attempt is not counted, and the move is recorded with reason
    /// <see cref="JobTransitionReason.Shutdown"/>, the given node and no failure. Reads the store's clock once and changes
    /// nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The job can be claimed at once, without waiting for its lease to end; it waits behind the jobs of its priority
    /// already enqueued, as one taken back by <see cref="RecoverExpiredLeasesAsync"/> does. The run whose claim it ends is
    /// stale from then on, so its renewals, completions and failures are refused.
    /// </para>
    /// <para>
    /// A job whose cancellation was requested is not handed back, since its cancellation, not a new attempt, decides how
    /// it ends. A call whose outcome is unknown may have released the job; repeating it then returns false.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run is handed back.</param>
    /// <param name="node">The id of the node that ran it and is shutting down.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// True when the job was released; false, with nothing changed, when it is unknown, not processing, held under
    /// another token, or its cancellation was requested.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct);

    /// <summary>
    /// Cancels a job for an application or operator. Reads the store's clock once. A job that is
    /// <see cref="JobState.Scheduled"/>, <see cref="JobState.Enqueued"/>, <see cref="JobState.Awaiting"/>,
    /// <see cref="JobState.Failed"/> or <see cref="JobState.Unroutable"/> becomes <see cref="JobState.Cancelled"/> at once,
    /// with no retryAt, and the move is recorded with reason <see cref="JobTransitionReason.Cancelled"/> and the given
    /// node. A <see cref="JobState.Processing"/> job stays processing, and its cancellation request is recorded
    /// (<see cref="JobInfo.CancellationRequested"/>) with no transition; the node running it learns of it from
    /// <see cref="GetCancellationRequestsAsync"/>. A finished job is left as it is. A job the call cancels takes its
    /// awaiting continuations with it, all the way down, as the interface's remarks say.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The check and the change are one atomic step against claims, promotions, returns from Unroutable and lease
    /// recovery, so a job is either cancelled before any of them moves it, and then never claimed, or cancelled or
    /// requested in the state they left it in. A job is never cancelled while a run holds its current lease.
    /// </para>
    /// <para>
    /// Repeating the call is harmless: it changes nothing more, and reports the job as it is. A request stays recorded
    /// on the job after it leaves processing.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="node">The id of the node that cancels it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The job as the call left it and whether the call changed it; null when the store has no job with that id.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct);

    /// <summary>
    /// Reads the <see cref="JobState.Processing"/> jobs whose lease the given node holds and whose cancellation was
    /// requested, so that node can signal their handlers' tokens. Changes nothing.
    /// </summary>
    /// <param name="node">The id of the node running the jobs.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The jobs' ids, ordered by id; empty when there are none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct);

    /// <summary>
    /// Marks a <see cref="JobState.Processing"/> job held under the given lease token, whose cancellation was requested,
    /// <see cref="JobState.Cancelled"/>: its lease ends, its attempt number stays, the run's parameters are stored when
    /// given, and the move is recorded with reason <see cref="JobTransitionReason.Cancelled"/>, the given node and the
    /// failure, if any. Reads the store's clock once. The job's awaiting continuations are cancelled in the same atomic
    /// step, all the way down, as the interface's remarks say.
    /// </summary>
    /// <remarks>
    /// The caller is the node running the job, once its run ended without succeeding or being dead-lettered. A call
    /// whose outcome is unknown may have marked the job; repeating it then returns null.
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run ended.</param>
    /// <param name="node">The id of the node that ran it.</param>
    /// <param name="failure">
    /// The exception the attempt failed with, when it threw one other than OperationCanceledException or timed out; null
    /// when its handler honoured the cancellation or was abandoned at shutdown.
    /// </param>
    /// <param name="parameters">
    /// The job's parameters as the run left them, which replace the stored ones in the same atomic step; null leaves the
    /// stored ones as they are. The rules are those of <see cref="MarkJobSucceededAsync"/>.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the job is marked, the continuations the call cancelled with it, possibly none; null, with nothing changed,
    /// when it is unknown, not processing, held under another token, or its cancellation was not requested.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="failure"/> or <paramref name="parameters"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or a parameter's key or value is not one every store can keep.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct);

    /// <summary>
    /// Records, in the attempt that the claim with the given lease token started, that its handler kept running after
    /// its node gave it up, and why: on that attempt's <see cref="JobTransitionReason.Claimed"/> transition
    /// (<see cref="JobTransition.Detachment"/>). Changes nothing else, and records no transition.
    /// </summary>
    /// <remarks>
    /// The attempt is found whatever the job's state, also after the job moved on. Only the first record of an attempt
    /// is kept: repeating the call, with either reason, changes nothing more.
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim that started the attempt.</param>
    /// <param name="detachment">Why the handler runs on without its claim.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// True when the attempt is recorded, by this call or an earlier one; false, with nothing changed, when the store
    /// has no such job, or no attempt of it started under that token.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="detachment"/> is not a defined value.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct);

    /// <summary>
    /// Requeues a finished job for an application or operator: a <see cref="JobState.Succeeded"/>,
    /// <see cref="JobState.DeadLettered"/> or <see cref="JobState.Cancelled"/> job, or only one in
    /// <paramref name="requiredState"/> when it is given, becomes <see cref="JobState.Enqueued"/> under the same id, with
    /// its attempt number at zero, its cancellation request cleared and no retryAt, and waits behind the jobs of its
    /// priority already enqueued. The move is recorded with reason <see cref="JobTransitionReason.Requeued"/> and the
    /// given node, after the history the job already has. Its stored result, if any, is removed in the same step: a
    /// requeued job has none until it succeeds again. Reads the store's clock once and changes nothing else: its payload,
    /// parameters, max attempts and the rest stay as they are.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job in any other state is left unchanged, as <see cref="JobRequeueOutcome.StateRefused"/>. So is a job with a
    /// unique key that another active job holds (see <see cref="CreateJobAsync"/> for the active states), as
    /// <see cref="JobRequeueOutcome.KeyHeld"/>: requeuing it would make a second active job with that key. A requeued job
    /// with a unique key holds it again.
    /// </para>
    /// <para>
    /// The check of the state and the key and the change are one atomic step against every other call, so of two calls
    /// that requeue the same job, or that requeue and create jobs with one key, at most one makes a job active, and no
    /// reader ever sees the job enqueued with its earlier attempt number or cancellation request. A call whose outcome is
    /// unknown may have requeued the job; repeating it then finds the job enqueued and refuses it.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="node">The id of the node that requeues it.</param>
    /// <param name="requiredState">
    /// The one finished state the job may be requeued from, such as <see cref="JobState.DeadLettered"/> for a bulk requeue
    /// of dead letters; null for any of the three.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What the call did, with the job as the call left it; null when the store has no job with that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="requiredState"/> is not a finished state.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct);

    /// <summary>
    /// Reads one page of the ids of the <see cref="JobState.DeadLettered"/> jobs that match the query, for a bulk
    /// requeue. Changes nothing.
    /// </summary>
    /// <remarks>
    /// The page holds the ids after <see cref="JobIndexPage.After"/>, in ascending ordinal order, at most
    /// <see cref="JobIndexPage.Size"/> of them, each read from one consistent state. A job is dead-lettered at the time
    /// of its latest transition, the one into <see cref="JobState.DeadLettered"/>. While a caller pages through, a job
    /// dead-lettered and matching the whole time is returned exactly once; one that changes meanwhile may or may not be.
    /// </remarks>
    /// <param name="query">Which dead-lettered jobs match.</param>
    /// <param name="page">Which page to read.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The page's ids; fewer than the page size, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct);

    /// <summary>
    /// Deletes a job for an application or operator, in any state but <see cref="JobState.Processing"/>: the job is
    /// removed with its history, its parameters, its captured log, its progress and its entries in the secondary index
    /// (<see cref="IJobIndex"/>), and a unique key it held is free. Records no transition for the job, since nothing of it
    /// is left to hold one. In the same step its awaiting continuations are cancelled, with reason
    /// <see cref="JobTransitionReason.ParentRemoved"/> and those below them with reason ParentCancelled, and, for a member,
    /// its batch is moved as the interface's remarks say. Reads the store's clock once for those transitions and changes
    /// nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="JobState.Processing"/> job is left unchanged, also when its cancellation was requested: a run holds
    /// its lease, so it must be cancelled and leave processing first.
    /// </para>
    /// <para>
    /// The check and the removal are one atomic step against claims, promotions and every other call, so a job deleted
    /// before a claim is never claimed, and one claimed first is refused. A removed job is gone from then on: it is never
    /// promoted, claimed or returned by any read, and its id is never given to another job. Repeating the call is
    /// harmless: it then finds no job.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="node">The id of the node that deletes it, recorded on the transitions of the continuations it cancels.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The job as the call found it, which was removed unless its state is <see cref="JobState.Processing"/>, and what the
    /// removal resolved; null when the store has no job with that id.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct);

    /// <summary>
    /// Pauses or resumes a queue for every node sharing the store: no job is claimed from a paused queue. Changes nothing
    /// else; the queue's jobs keep their state, attempt and order, and jobs still go into it.
    /// </summary>
    /// <remarks>A queue need not hold or have held a job: one paused before its first job holds that job back.</remarks>
    /// <param name="queue">The queue's name.</param>
    /// <param name="paused">True to pause it, false to resume it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the queue changed; false when it already was as asked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="queue"/> is not a queue name every store can keep (see <see cref="NewJob"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct);

    /// <summary>
    /// Sets or removes a queue's concurrency limit: the most jobs of the queue that may be processing at once across
    /// every node sharing the store. A claim checks it in the same atomic step as it claims. Changes nothing else.
    /// </summary>
    /// <remarks>
    /// A limit lowered below the jobs already processing stops no job: new claims from the queue wait until fewer than
    /// the limit are processing.
    /// </remarks>
    /// <param name="queue">The queue's name.</param>
    /// <param name="limit">The limit, at least 1; null to remove it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the limit changed; false when it already was as asked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="queue"/> is not a queue name every store can keep (see <see cref="NewJob"/>).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct);

    /// <summary>
    /// Turns the maintenance pause on or off for every node sharing the store: while it is on, no job is claimed from
    /// any queue. Changes nothing else; queue pauses and limits stay as they are, and due jobs are still promoted.
    /// </summary>
    /// <param name="maintenanceOn">True to turn it on, false to turn it off.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the pause changed; false when it already was as asked.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct);

    /// <summary>Reads the maintenance pause and every queue that is paused or has a concurrency limit. Changes nothing.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The controls as they are now.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct);

    /// <summary>
    /// Records a heartbeat of a running worker node. Reads the store's clock once. The node's record gets that time as
    /// its latest heartbeat, the heartbeat's names and the store's namespace (<see cref="NodeRecord.Namespace"/>),
    /// replacing what the node's earlier heartbeat recorded. Nothing else changes, so the call costs the same however
    /// many jobs the store holds.
    /// </summary>
    /// <remarks>
    /// Repeating a heartbeat is harmless: it moves the latest heartbeat on. A record is kept after its node stops
    /// sending heartbeats; whether the node counts is decided from its latest heartbeat.
    /// </remarks>
    /// <param name="heartbeat">The node and the names it has handlers for.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentNullException"><paramref name="heartbeat"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct);

    /// <summary>
    /// Returns to <see cref="JobState.Enqueued"/> up to <paramref name="maxCount"/> <see cref="JobState.Unroutable"/>
    /// jobs whose name is one of the heartbeat's names. Reads the store's clock once; changes only the state of the jobs
    /// it returns, records each with reason <see cref="JobTransitionReason.HandlerRegistered"/> and the heartbeat's node,
    /// and each waits from then before it can be marked Unroutable again.
    /// </summary>
    /// <remarks>
    /// Each job is returned once, however many callers on any number of nodes return at the same time. A call that fails
    /// or is cancelled after it started may have returned some jobs; calling again returns the rest.
    /// </remarks>
    /// <param name="heartbeat">The node and the names it has handlers for.</param>
    /// <param name="maxCount">The most jobs to return, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The ids of the jobs this call returned; fewer than <paramref name="maxCount"/>, possibly none, when no more qualified.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="heartbeat"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct);

    /// <summary>
    /// Marks <see cref="JobState.Unroutable"/> the <see cref="JobState.Enqueued"/> jobs that have been enqueued for
    /// longer than <paramref name="unroutableAfter"/> and whose name no live node's record lists, of the nodes that
    /// belong to the store's namespace (<see cref="NodeRecord.BelongsTo"/>). Reads the store's clock
    /// once; changes only the state of the jobs it marks, and records each with reason
    /// <see cref="JobTransitionReason.Unroutable"/>. Attempt, payload, retryAt and lease are left as they were.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job has been enqueued since its latest transition to <see cref="JobState.Enqueued"/>, as its history records it,
    /// so a job promoted or returned from <see cref="JobState.Unroutable"/> waits the whole time again. A node is live
    /// while less than <paramref name="nodeLostAfter"/> has passed since its latest heartbeat
    /// (<see cref="NodeRecord.IsAliveAt"/>). Both are judged by the store's clock.
    /// </para>
    /// <para>
    /// The jobs enqueued longest move first. Reading the records and marking each job is one atomic step against
    /// heartbeats, claims and other callers, so a job is never marked while a live node lists its name, and callers on
    /// any number of nodes at once mark each job once. A call that fails or is cancelled after it started may have
    /// marked some jobs.
    /// </para>
    /// </remarks>
    /// <param name="unroutableAfter">How long a job waits unclaimed before it can be marked; positive.</param>
    /// <param name="nodeLostAfter">How long a node may go without a heartbeat before its names no longer count; positive.</param>
    /// <param name="maxCount">The most jobs to mark, at least 1.</param>
    /// <param name="node">The id of the node that marks them.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The jobs this call marked, as it left them; fewer than <paramref name="maxCount"/>, possibly none, when no more qualified.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A duration is not positive, or <paramref name="maxCount"/> is less than 1.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct);

    /// <summary>
    /// Reads every node record of the store's namespace, live or lost, and every record that names no namespace, ordered
    /// by node id. Changes nothing.
    /// </summary>
    /// <remarks>
    /// A record with no namespace is a node of an earlier release, which sees every namespace's jobs; it is returned in
    /// every namespace so a node can find it, and it counts as the default namespace's (<see cref="NodeRecord.BelongsTo"/>).
    /// </remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The records; empty when no such worker node has sent a heartbeat to this store.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct);

    /// <summary>
    /// Reads one page of the node records <see cref="GetNodesAsync(CancellationToken)"/> reads: those whose node id
    /// follows <paramref name="after"/>, ascending by node id, at most <paramref name="maxCount"/> of them. Changes
    /// nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Node ids are compared ordinally, by UTF-16 code unit, or, by a store whose documentation says so, by Unicode code
    /// point; the two orders differ only where, at the first position two ids differ, one holds a character from U+E000
    /// to U+FFFF and the other one beyond U+FFFF. Every page is read in the same order, and <paramref name="after"/> is
    /// compared in it.
    /// </para>
    /// <para>
    /// The read costs one page however many nodes and jobs the store holds. While a caller pages through, passing the last
    /// node id of each page as <paramref name="after"/>, a record kept the whole time is returned exactly once; one that
    /// comes or goes meanwhile may or may not be.
    /// </para>
    /// </remarks>
    /// <param name="after">The node id the page starts after, or null for the first page. It need not be a node's.</param>
    /// <param name="maxCount">The most records to read, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The records; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentException"><paramref name="after"/> is not a node id every store can keep. The message never quotes it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Reads the latest heartbeat among the node records <see cref="GetNodesAsync(CancellationToken)"/> reads that count
    /// as the store namespace's (<see cref="NodeRecord.BelongsTo"/>), stopped nodes' included: whether a worker runs, and
    /// when one was last seen. Changes nothing.
    /// </summary>
    /// <remarks>The read costs one seek however many nodes the store has records of, through what it keeps them by.</remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The latest <see cref="NodeRecord.LastHeartbeatAt"/>; null when no such record is kept.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct);

    /// <summary>
    /// Reads one page of the nodes of the store's namespace seen since a time: those whose record, counting as the
    /// namespace's (<see cref="NodeRecord.BelongsTo"/>), holds a heartbeat at or after <paramref name="heartbeatSince"/>,
    /// and those with a metrics sample of the namespace taken at or after <paramref name="sampleSince"/>, each once, whose
    /// node id follows <paramref name="after"/>, ascending by node id, at most <paramref name="maxCount"/> of them, each
    /// with its record when it has one. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Node ids are compared as <see cref="GetNodePageAsync"/> compares them, and every page is read in the same order.
    /// </para>
    /// <para>
    /// The read never reads the samples themselves: it costs about one probe per node whose samples the store keeps, from
    /// <paramref name="after"/> to the page's last node, however many samples each holds, and one per node whose
    /// heartbeat is at or after <paramref name="heartbeatSince"/>. A store that reads otherwise says so in its
    /// documentation. While a caller pages through, passing the last node id of each page as
    /// <paramref name="after"/>, a node seen within both times the whole time is returned exactly once; one first seen,
    /// or no longer seen, meanwhile may or may not be.
    /// </para>
    /// </remarks>
    /// <param name="heartbeatSince">The earliest heartbeat that makes a node seen, by the store's clock, as heartbeats are stamped.</param>
    /// <param name="sampleSince">
    /// The earliest sample that makes a node seen, judged against the time each node gave its samples; null to judge
    /// nodes by their heartbeats alone.
    /// </param>
    /// <param name="after">The node id the page starts after, or null for the first page. It need not be a node's.</param>
    /// <param name="maxCount">The most nodes to read, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The nodes; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentException"><paramref name="after"/> is not a node id every store can keep. The message never quotes it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Reads how long the job that has waited longest to be claimed has waited: the store's current time minus when it
    /// last entered <see cref="JobState.Enqueued"/>, as its history records it, over the enqueued jobs in queues that
    /// are not paused. Reads the store's clock once. Changes nothing.
    /// </summary>
    /// <remarks>
    /// Jobs held back by a queue's concurrency limit count; jobs in a paused queue do not, and while the maintenance
    /// pause is on nothing does, since an operator stopped those claims on purpose. Scheduled, failed and unroutable
    /// jobs do not count until they are enqueued.
    /// </remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The longest wait; <see cref="TimeSpan.Zero"/> when no job counts.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct);

    /// <summary>
    /// Reads every recurring job of the store's namespace, of every origin and state, ordered by name. Changes nothing.
    /// </summary>
    /// <remarks>
    /// A starting node calls it before migrating, to check recurring job names, so it must work at every schema version
    /// the node accepts or migrates from: each job's name and origin are kept by every version. A store with no Bellhop
    /// schema yet returns an empty list rather than fail.
    /// </remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The recurring jobs as they are now, each with its current version; empty when there are none.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct);

    /// <summary>
    /// Reads one page of the store namespace's recurring jobs, of every origin and state: those whose name follows
    /// <paramref name="after"/>, ascending by name, at most <paramref name="maxCount"/> of them. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Names are compared ordinally, by UTF-16 code unit, or, by a store whose documentation says so, by Unicode code
    /// point; the two orders differ only where, at the first position two names differ, one holds a character from U+E000
    /// to U+FFFF and the other one beyond U+FFFF. Every page is read in the same order, and <paramref name="after"/> is
    /// compared in it.
    /// </para>
    /// <para>
    /// The read costs one page however many recurring jobs the store holds, unlike
    /// <see cref="GetRecurringJobsAsync(CancellationToken)"/>, and needs the store's current schema. While a caller pages
    /// through, passing the last name of each page as <paramref name="after"/>, a recurring job stored the whole time is
    /// returned exactly once, in the version current when its page was read; one added or removed meanwhile may or may
    /// not be.
    /// </para>
    /// </remarks>
    /// <param name="after">The name the page starts after, or null for the first page. It need not be a stored job's.</param>
    /// <param name="maxCount">The most jobs to read, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The recurring jobs, each with its current version; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentException"><paramref name="after"/> is not a recurring job name every store can keep. The message never quotes it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Reads the recurring job of the store's namespace named <paramref name="name"/>, of any origin and state, in its
    /// current version, by its name alone: a read whose cost does not grow with the recurring jobs stored. Changes nothing.
    /// </summary>
    /// <remarks>
    /// It reads the job as <see cref="GetRecurringJobsAsync(CancellationToken)"/> reads it, and needs the store's current
    /// schema, as <see cref="GetRecurringJobPageAsync"/> does.
    /// </remarks>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The recurring job; null when the namespace holds none with that name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a recurring job name every store can keep. The message never quotes it.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct);

    /// <summary>
    /// Stores a new recurring job in the store's namespace, only if no recurring job of any origin, in any namespace, has
    /// its name: the store keeps at most one per name however many callers on any number of nodes add it at once. The
    /// store gives the record a new version and ignores the one it is given. Changes nothing else, but for an add that
    /// lands: any occurrence of the name still waiting, which a trigger now that landed after the name's removal can
    /// leave, belongs to the removed job and is skipped with <see cref="RecurringOccurrenceSkipReason.Removed"/> in the
    /// same step, as <see cref="StartWaitingOccurrencesAsync"/> would skip it.
    /// </summary>
    /// <param name="job">The recurring job.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// True when the job was stored; false when a recurring job with its name exists in the store's namespace, which is
    /// left as it was.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="job"/> is not one every store can keep.</exception>
    /// <exception cref="InvalidOperationException">
    /// Another namespace holds a recurring job with the name, since names are unique across the store; nothing was
    /// stored. The message does not name that namespace.
    /// </exception>
    /// <exception cref="NotSupportedException">The store cannot keep something the job asks for; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct);

    /// <summary>
    /// Creates an occurrence of a recurring job and decides it by the request's overlap policy, against the earlier
    /// occurrences of the recurring job with that name, in one atomic step. Reads the store's clock once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An earlier occurrence is in the way while it is <see cref="RecurringOccurrenceState.Waiting"/>, or
    /// <see cref="RecurringOccurrenceState.Started"/> with a job that is unfinished: stored, and not
    /// <see cref="JobState.Succeeded"/>, <see cref="JobState.DeadLettered"/>, <see cref="JobState.Cancelled"/> or
    /// <see cref="JobState.Unroutable"/>. A job that left one of those states again, such as an Unroutable job returned
    /// to Enqueued, is unfinished again. With nothing in the way the occurrence starts, whatever the policy. Otherwise
    /// <see cref="OverlapPolicy.Skip"/> skips it with <see cref="RecurringOccurrenceSkipReason.Overlap"/>;
    /// <see cref="OverlapPolicy.Queue"/> records it waiting while fewer than <see cref="NewOccurrence.MaxQueuedOccurrences"/>
    /// occurrences of the recurring job wait, and skips it with <see cref="RecurringOccurrenceSkipReason.QueueFull"/>
    /// when that many do; <see cref="OverlapPolicy.Allow"/> starts it; <see cref="OverlapPolicy.CancelPrevious"/> starts
    /// it and cancels every earlier occurrence's unfinished job as <see cref="CancelJobAsync"/> does, with reason
    /// <see cref="JobTransitionReason.Cancelled"/>: at once when it is not processing, and by recording its cancellation
    /// request when it is.
    /// </para>
    /// <para>
    /// An occurrence that starts gets the request's job, created as <see cref="CreateJobAsync"/> creates a job without a
    /// time and recorded with reason <see cref="JobTransitionReason.Created"/>, and every earlier occurrence's
    /// <see cref="JobState.Unroutable"/> job is cancelled with reason <see cref="JobTransitionReason.Superseded"/>. A
    /// skipped or waiting occurrence changes no job. The decision, the occurrence, its job and every cancellation are one
    /// write: concurrent calls for one recurring job, from any number of threads or nodes, decide one after another, so
    /// two of them never both find nothing in the way.
    /// </para>
    /// <para>
    /// The decision never fails because of what is in the way. The recurring job's definition is not read or changed,
    /// so the call works whatever its state, and whether it is stored; an occurrence of a name that is not stored which
    /// waits is later skipped instead of started (<see cref="StartWaitingOccurrencesAsync"/>). A store that cannot keep occurrences throws
    /// <see cref="NotSupportedException"/> and changes nothing.
    /// </para>
    /// </remarks>
    /// <param name="occurrence">The occurrence, its policy and its job.</param>
    /// <param name="node">The id of the node that creates it, recorded with every job transition the call makes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The occurrence as stored, the job it enqueued, and the earlier jobs the call cancelled or requested to cancel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="occurrence"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="NotSupportedException">The store cannot keep occurrences; nothing was changed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct);

    /// <summary>
    /// Starts waiting occurrences whose turn has come: for each recurring job with a waiting occurrence, the earliest one
    /// once none of the occurrences created before it is in the way, as <see cref="CreateOccurrenceAsync"/> judges it.
    /// Reads the store's clock once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each start is one atomic step that checks the occurrences again: the occurrence's job, the one it was created
    /// with, is created as <see cref="CreateOccurrenceAsync"/> creates it, the occurrence is recorded
    /// <see cref="RecurringOccurrenceState.Started"/> with that job, and every earlier occurrence's
    /// <see cref="JobState.Unroutable"/> job is cancelled with reason <see cref="JobTransitionReason.Superseded"/>. Since
    /// the started job is then unfinished, the occurrences behind it keep waiting, so a recurring job's waiting
    /// occurrences start one at a time in the order they were created.
    /// </para>
    /// <para>
    /// A waiting occurrence whose name has no stored recurring job, which a trigger now that lands just after the
    /// removal leaves, is skipped with <see cref="RecurringOccurrenceSkipReason.Removed"/> instead, whatever is in its way,
    /// and recorded as the last outcome (<see cref="GetLastOutcomeAsync"/>): nothing starts for a removed job.
    /// </para>
    /// <para>
    /// Callers on any number of nodes at once start each waiting occurrence once, with one job. A call that fails or is
    /// cancelled after it started may have started some occurrences; calling again starts the rest. A store that keeps
    /// no occurrences starts none.
    /// </para>
    /// </remarks>
    /// <param name="maxCount">The most occurrences to start or skip, at least 1.</param>
    /// <param name="node">The id of the node that starts them.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// What each start or skip did; fewer than <paramref name="maxCount"/>, possibly none, when no more could start or be
    /// skipped.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct);

    /// <summary>Reads every occurrence of the recurring job with the given name, oldest first. Changes nothing.</summary>
    /// <param name="recurringJobName">The recurring job's name; it need not be stored any more.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The occurrences as they are now; empty when there are none, also from a store that keeps none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="recurringJobName"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct);

    /// <summary>
    /// Reads the latest occurrences of the recurring job with the given name, newest first by id, each with its job's
    /// state and the start and end of the job's latest attempt (<see cref="RecurringOccurrenceRun"/>). Changes nothing.
    /// </summary>
    /// <remarks>
    /// Only occurrences of the name in the store's namespace are read, as <see cref="GetOccurrencesAsync"/> reads them;
    /// another name's never appear. A started occurrence whose job retention or a delete removed has no job state and no
    /// attempt times.
    /// </remarks>
    /// <param name="recurringJobName">The recurring job's name; it need not be stored any more.</param>
    /// <param name="maxCount">The most occurrences to read, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The newest <paramref name="maxCount"/> occurrences, or fewer; empty when there are none, also from a store that
    /// keeps none.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="recurringJobName"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct);

    /// <summary>
    /// Removes up to <paramref name="maxCount"/> finished jobs whose state's retention has passed: a
    /// <see cref="JobState.Succeeded"/>, <see cref="JobState.Cancelled"/> or <see cref="JobState.DeadLettered"/> job that
    /// has been in that state for longer than the retention given for it. Each is removed as <see cref="DeleteJobAsync"/>
    /// removes a job, with its history, its parameters, its captured log, its progress and its entries in the secondary index, and no
    /// transition is recorded for it; in the same step its awaiting continuations are cancelled, with reason
    /// <see cref="JobTransitionReason.ParentRemoved"/> and those below them with reason ParentCancelled. Reads the store's
    /// clock once and changes nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job has been in its state since its latest transition, as its history records it, so a job requeued and
    /// finished again counts from when it finished last; both times are the store's. A member of a batch that is
    /// <see cref="BatchState.Open"/> or <see cref="BatchState.Completed"/> is never removed here, so the batch can still
    /// complete or succeed; <see cref="RemoveExpiredBatchesAsync"/> removes it with its batch. A batch continuation is no
    /// member, and a job whose batch is no longer stored is a member of nothing. A job in any other state is never removed,
    /// however old it is.
    /// </para>
    /// <para>
    /// Each job's check and removal are one atomic step against every other call, so a job that a requeue or a claim has
    /// moved first is left, and callers on any number of nodes at once remove each expired job exactly once; no caller
    /// has to be chosen to clean up. A call that fails or is cancelled after it started may have removed some jobs, and
    /// calling again removes the rest. Which expired jobs a call removes first is the store's choice.
    /// </para>
    /// </remarks>
    /// <param name="succeededRetention">How long a succeeded job is kept; positive.</param>
    /// <param name="cancelledRetention">How long a cancelled job is kept; positive.</param>
    /// <param name="deadLetteredRetention">How long a dead-lettered job is kept; positive.</param>
    /// <param name="maxCount">The most jobs to remove, at least 1.</param>
    /// <param name="node">The id of the node that removes them, recorded on the transitions of the continuations it cancels.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The jobs this call removed, as it found them, fewer than <paramref name="maxCount"/>, possibly none, when no more
    /// had expired; and the continuations their removal cancelled.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A retention is not positive, or <paramref name="maxCount"/> is less than 1.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct);

    /// <summary>Reads the outcome last recorded for the recurring job with the given name. Changes nothing.</summary>
    /// <remarks>
    /// <para>
    /// The store records an outcome in the same atomic step as what caused it, by the store's clock, replacing the one
    /// before: when an occurrence's job reaches <see cref="JobState.Succeeded"/>, <see cref="JobState.DeadLettered"/> or
    /// <see cref="JobState.Cancelled"/>, by whichever call moves it there, and when an occurrence is skipped, for any
    /// reason. Nothing else changes it: a job that fails and waits for its retry, becomes Unroutable, is requeued or is
    /// deleted leaves it as it was, and a requeued job that ends again records its new outcome.
    /// </para>
    /// <para>
    /// The outcome belongs to the name, as occurrences do, so a removed job's last outcome is still read for one created
    /// again with its name until the new one records its own.
    /// </para>
    /// </remarks>
    /// <param name="recurringJobName">The recurring job's name; it need not be stored any more.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The last outcome; null while none is recorded, always from a store that keeps no occurrences.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="recurringJobName"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct);

    /// <summary>
    /// Reads the last outcome of each of the recurring jobs named, as <see cref="GetLastOutcomeAsync"/> reads one, in one
    /// read whose cost follows the number of names, not the number stored. Changes nothing.
    /// </summary>
    /// <remarks>A name given more than once is read once. The outcomes need not be read from one consistent state.</remarks>
    /// <param name="recurringJobNames">The recurring jobs' names, at most 1000; they need not be stored any more.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The last outcome of each name that has one recorded, by name, compared ordinally; a name with none, always on a
    /// store that keeps no occurrences, has no entry.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="recurringJobNames"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="recurringJobNames"/> holds more than 1000 names, a null, or a name no store can keep. The message
    /// never quotes it.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct);

    /// <summary>
    /// Reads the <see cref="RecurringJobState.Active"/> recurring jobs whose NextRunAt is not later than the store's
    /// current time: the ones a scheduled trigger finds due. Reads the store's clock once and changes nothing.
    /// </summary>
    /// <remarks>
    /// The jobs come from the NextRunAt index, earliest NextRunAt first, so a poll costs the same however many recurring
    /// jobs are stored. The maintenance pause is not read: the trigger's write checks it. A store that keeps no
    /// occurrences finds nothing due, so no node triggers on it.
    /// </remarks>
    /// <param name="maxCount">The most jobs to read, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The due jobs as they are now, each with its current version; fewer than <paramref name="maxCount"/>, possibly none, when no more are due.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct);

    /// <summary>
    /// Replaces or removes a recurring job, in one atomic compare-and-set: only when the stored job with the read job's
    /// name, in the store's namespace, still has the read job's version, so its state, NextRunAt and definition are all
    /// still what the writer read, and a write of a name another namespace holds loses as one of a name never stored;
    /// only while the store's clock is earlier than <see cref="RecurringJobWrite.LandsBefore"/>, when it is given; and,
    /// for a trigger, only while the maintenance pause is off and the job's NextRunAt has come by the store's clock, so a
    /// clock gone back since the read triggers nothing early. Reads the store's clock once. The replacement gets a new
    /// version; the store ignores the one it is given.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every write that changes a recurring job's state, NextRunAt or definition, or removes it, goes through this call.
    /// A write that loses changes nothing, and never brings back a job removed after it was read; the writer reads again
    /// and decides anew. Of two writes prepared from the same read, at most one lands. Since the condition includes the
    /// time from which the writer's decision would change, what the write decided from its read still holds by the
    /// store's clock at the write.
    /// </para>
    /// <para>
    /// A write that lands and stops the job also skips every occurrence of its name still waiting, in the same atomic
    /// step: with <see cref="RecurringOccurrenceSkipReason.Paused"/> when it moves an
    /// <see cref="RecurringJobState.Active"/> job to <see cref="RecurringJobState.Paused"/>,
    /// <see cref="RecurringOccurrenceSkipReason.Orphaned"/> when it moves a job that is not orphaned to
    /// <see cref="RecurringJobState.Orphaned"/>, and <see cref="RecurringOccurrenceSkipReason.Removed"/> when it removes
    /// the job. Each skip is recorded as the job's last outcome (<see cref="GetLastOutcomeAsync"/>), by the store's clock.
    /// Any other write, such as an edit, a resume or a restore, skips nothing, and no write changes an occurrence that
    /// started or its job.
    /// </para>
    /// <para>
    /// A trigger's write then creates its occurrences in order, each created and decided as
    /// <see cref="CreateOccurrenceAsync"/> creates and decides one, against the earlier occurrences, those of the same
    /// write included, with every job transition recorded with <paramref name="node"/>. So the next run's move and the
    /// occurrences are one write: however many nodes trigger the job, each due instant gets at most one occurrence.
    /// </para>
    /// <para>
    /// A write with <see cref="RecurringJobWrite.Missed"/> stores a <see cref="RecurringMiss"/> of them in the same atomic
    /// step, with a new id, the store's time, and the occurrences the write created for them as it decided them. A write
    /// that loses records nothing. A store that cannot keep occurrences throws <see cref="NotSupportedException"/> for a
    /// write that creates any, and changes nothing; one that cannot keep miss records writes the job without one.
    /// </para>
    /// </remarks>
    /// <param name="write">The job as read, what to store instead, and the write's conditions.</param>
    /// <param name="node">The id of the node that writes, recorded with every job transition a trigger makes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What the write did; null, with nothing changed, when it lost.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="write"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or the replacement is not one every store can keep.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The store cannot keep something the replacement asks for, or the occurrences of a trigger; nothing was changed.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct);

    /// <summary>
    /// Reads the recorded misses of every recurring job with an id greater than <paramref name="after"/>, in ascending id
    /// order, which is the order they were recorded in. Changes nothing.
    /// </summary>
    /// <remarks>
    /// Paging with the last id read as <paramref name="after"/> returns each record once. A record is kept after its job
    /// is removed, until <see cref="RemoveExpiredRecurringMissesAsync"/> removes it.
    /// </remarks>
    /// <param name="after">The id after which to read; 0 for the first.</param>
    /// <param name="maxCount">The most records to read, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The records; fewer than <paramref name="maxCount"/>, possibly none, when no more follow, and none from a store that keeps none.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="after"/> is negative, or <paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Removes up to <paramref name="maxCount"/> recorded misses written longer than <paramref name="retention"/> ago, by
    /// the store's clock, whether or not their recurring job is still stored. Reads the store's clock once and changes
    /// nothing else.
    /// </summary>
    /// <remarks>
    /// Each record's check and removal are one atomic step, so callers on any number of nodes at once remove each one
    /// once. A call that fails or is cancelled after it started may have removed some; calling again removes the rest.
    /// </remarks>
    /// <param name="retention">How long a record is kept; positive.</param>
    /// <param name="maxCount">The most records to remove, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many records the call removed; fewer than <paramref name="maxCount"/> when no more had expired.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="retention"/> is not positive, or <paramref name="maxCount"/> is less than 1.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct);

    /// <summary>
    /// Claims one given job, as <see cref="ClaimJobAsync"/> claims the next one, for the node that runs a job in the call
    /// that created it (Inline execution). Reads the store's clock once. When the job is <see cref="JobState.Enqueued"/>,
    /// it becomes <see cref="JobState.Processing"/> with <paramref name="node"/> as its lease owner, a new lease token,
    /// its attempt number increased by one and its lease ending at the store's time plus
    /// <paramref name="leaseDuration"/>; the move is recorded with reason <see cref="JobTransitionReason.Claimed"/>, and
    /// a start is recorded for its rate-limit key while the key has a rate limit. Nothing else changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The job is claimed only under the conditions <see cref="ClaimJobAsync"/> reads for it: not while the maintenance
    /// pause is on, nor while its queue is paused or already has as many jobs processing, across all nodes, as its
    /// concurrency limit; not while as many <see cref="JobState.Processing"/> jobs with its
    /// <see cref="JobInfo.ConcurrencyKey"/>, on any node and in any queue, as the key's Max
    /// (<see cref="SetConcurrencyKeyMaxAsync"/>; 1 when none is set); and not while its <see cref="JobInfo.RateLimitKey"/>
    /// has a rate limit (<see cref="SetRateLimitAsync"/>) and as many starts with that key as the limit lie in the current
    /// window. Its <see cref="JobInfo.IsLongRunning"/> flag is not judged: the LongRunning limit is a worker's, and a
    /// node claims a job by id outside any worker. Its name and queue are not checked against anything else. The start is
    /// recorded as <see cref="ClaimJobAsync"/> records one, at the store's time of the claim.
    /// </para>
    /// <para>
    /// A job the call refuses is left as it is, and no start is recorded. When several refusals hold, the call answers the
    /// first of <see cref="JobClaimByIdOutcome.NotEnqueued"/>, <see cref="JobClaimByIdOutcome.ProcessingControls"/>,
    /// <see cref="JobClaimByIdOutcome.ConcurrencyKeyHeld"/> and <see cref="JobClaimByIdOutcome.RateLimitReached"/>. The
    /// check, the claim and the start are one atomic step against every other claim, so a job is never claimed twice and
    /// two claims never both count the same slot, key or rate free.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job to claim.</param>
    /// <param name="node">The id of the claiming node, recorded as the job's lease owner.</param>
    /// <param name="leaseDuration">How long the claim lasts without a renewal.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The claimed job with its lease token, as <see cref="JobClaimByIdOutcome.Claimed"/>; otherwise why nothing was
    /// claimed, with nothing changed.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="leaseDuration"/> is not positive, or the store's time plus it is not a representable time.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct);

    /// <summary>
    /// Counts the <see cref="JobState.Enqueued"/> jobs of each queue that has any, waiting to be claimed: those in a
    /// paused queue and those a queue's concurrency limit holds back included; scheduled, failed and unroutable jobs not.
    /// Changes nothing.
    /// </summary>
    /// <remarks>
    /// The queue-depth gauge reads it while metrics are collected, at most once per PollInterval on each node, so it must
    /// be one cheap query. The counts need not be one consistent snapshot across queues.
    /// </remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Each queue with at least one enqueued job, and how many it has; empty when no job is enqueued.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct);

    /// <summary>
    /// Reads one page of the queues: every queue in which a job of the store namespace is
    /// <see cref="JobState.Enqueued"/>, and every queue that is paused or has a concurrency limit, whose name follows
    /// <paramref name="after"/>, ascending by name, at most <paramref name="maxCount"/> of them, each with its enqueued
    /// jobs and its settings. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A queue's depth counts its jobs as <see cref="GetQueueDepthsAsync"/> does; its settings are shared by every
    /// namespace, as <see cref="GetProcessingControlsAsync"/> reads them, so a queue with a setting is listed in every
    /// namespace, also with no job. A queue that only held jobs, none of them enqueued now, is not listed.
    /// </para>
    /// <para>
    /// Names are compared ordinally, by UTF-16 code unit, or, by a store whose documentation says so, by Unicode code
    /// point; the two orders differ only where, at the first position two names differ, one holds a character from U+E000
    /// to U+FFFF and the other one beyond U+FFFF. Every page is read in the same order, and <paramref name="after"/> is
    /// compared in it.
    /// </para>
    /// <para>
    /// Finding the page's queues costs one page however many jobs wait; each listed queue's depth may cost that queue's
    /// enqueued jobs. The depths and settings need not be one consistent snapshot across queues. While a caller pages
    /// through, passing the last name of each page as <paramref name="after"/>, a queue listed the whole time is returned
    /// exactly once; one that comes or goes meanwhile may or may not be.
    /// </para>
    /// </remarks>
    /// <param name="after">The name the page starts after, or null for the first page. It need not be a listed queue's.</param>
    /// <param name="maxCount">The most queues to read, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The queues; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentException"><paramref name="after"/> is not a queue name every store can keep (see <see cref="NewJob"/>). The message never quotes it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Waits until the store learns that work may have arrived for a claim: a job entered <see cref="JobState.Enqueued"/>,
    /// or a change of the processing controls may admit claims it refused. A store that reports
    /// <see cref="StoreCapabilities.PushNotifications"/> completes the wait when another call, on any node, made such a
    /// change; any other store never completes it, and the node finds work by polling. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The worker's claim loop waits on this and on its PollInterval at once while it finds no job, and claims again when
    /// either ends, so a notification only makes a claim come sooner: missing one, or receiving one for work another node
    /// took, costs at most one poll or one claim that finds nothing.
    /// </para>
    /// <para>
    /// News that arrives while no call waits is kept for the next call, which then completes at once, so work that arrives
    /// between a claim that found nothing and the wait after it is not missed. A store whose notifications are lost, for
    /// example when its connection for them drops, keeps the call waiting rather than failing it, reports the loss in its
    /// own log, and restores them itself.
    /// </para>
    /// </remarks>
    /// <param name="ct">Ends the wait.</param>
    /// <returns>A task that completes when work may have arrived.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task WaitForWorkAsync(CancellationToken ct);

    /// <summary>
    /// Counts every stored job by its state, and, from the history of the <paramref name="window"/> before the store's
    /// time, the transitions into <see cref="JobState.Succeeded"/> and those that ended a failed attempt (see
    /// <see cref="JobCounts.FailedAttempts"/>). Reads the store's clock once and changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The counts are one consistent snapshot: every job is counted once, in the state it was in at one moment, and the
    /// window's transitions are those recorded by that moment. A transition is in the window when it was recorded later
    /// than the store's time minus <paramref name="window"/> and not later than the store's time; one exactly at the
    /// window's start is out.
    /// </para>
    /// <para>
    /// The dashboard reads it while someone views the overview, at most once per PollInterval on each dashboard, so it
    /// must be one query, one round trip. Jobs removed by retention, with their history, no longer count, so once
    /// retention removes jobs inside the window the recent counts are a lower bound.
    /// </para>
    /// </remarks>
    /// <param name="window">How far back from the store's time the recent counts reach; positive.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The counts, with the store's time they were read at.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="window"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct);

    /// <summary>
    /// Reads one page of the jobs that match the query, each as a summary, without its payload or parameters; read
    /// <see cref="GetJobAsync"/> for those. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job matches when it is in <see cref="JobQuery.State"/>; has one of <see cref="JobQuery.Names"/> and the
    /// <see cref="JobQuery.Queue"/>, compared ordinally; is filed under <see cref="JobQuery.Tag"/> in the
    /// <see cref="IJobIndex.TagIndex"/> index and under <see cref="JobQuery.CorrelationId"/> in the
    /// <see cref="IJobIndex.CorrelationIdIndex"/> index of this store; has <see cref="JobQuery.ParentId"/> as its
    /// <see cref="JobInfo.ParentId"/>; and was created from <see cref="JobQuery.CreatedFrom"/>, inclusive, to
    /// <see cref="JobQuery.CreatedBefore"/>, exclusive: each criterion the query gives. An index entry whose job does not
    /// exist matches nothing.
    /// </para>
    /// <para>
    /// The page holds the jobs whose ids come after <see cref="JobIndexPage.After"/> in descending ordinal order of their
    /// values, at most <see cref="JobIndexPage.Size"/> of them, read from one consistent state. Both built-in stores give
    /// ids whose ordinal order is the order the jobs were created in, so a page holds the newest jobs first. While a
    /// caller pages through, a job that matches the whole time is returned exactly once; one that changes meanwhile may or
    /// may not be.
    /// </para>
    /// </remarks>
    /// <param name="query">Which jobs match.</param>
    /// <param name="page">Which page to read.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The page's jobs, each summary as the job was when it was read; fewer than the page size, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct);

    /// <summary>
    /// Takes the notification lease for <paramref name="node"/>, when no unexpired one is held: with a new token, until
    /// the store's time plus <paramref name="leaseDuration"/>. Reads the store's clock once. Changes nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lease is held up to and including its expiry, so it can be taken once the store's time has passed it. The check
    /// and the take are one atomic step against every other take, renewal, release and lease-checked write, so at no
    /// instant of the store's clock do two takes hold an unexpired lease. A store never issues the same token twice, also
    /// across job leases, so a token identifies one take.
    /// </para>
    /// <para>
    /// A node that already holds the lease gets null like any other: it renews under its token instead. A call whose
    /// outcome is unknown may have taken a lease no node uses; it then expires.
    /// </para>
    /// </remarks>
    /// <param name="node">The id of the node taking it.</param>
    /// <param name="leaseDuration">How long the lease lasts from now without a renewal, by the store's clock.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The lease taken; null, with nothing changed, while an unexpired lease is held.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct);

    /// <summary>
    /// Renews the notification lease held under the given token while it is unexpired: it then ends at the store's time
    /// plus <paramref name="leaseDuration"/>, or stays where it was if that is later. Reads the store's clock once.
    /// </summary>
    /// <remarks>
    /// A lease that has expired is not renewed, even while no other node has taken it: its holder takes it again, with a
    /// new token, so a write prepared under the old one can never land.
    /// </remarks>
    /// <param name="leaseToken">The token of the take being renewed.</param>
    /// <param name="leaseDuration">How long the lease lasts from now, by the store's clock.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>When the lease now ends, by the store's clock; null, with nothing changed, when it is not held unexpired under the token.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct);

    /// <summary>
    /// Ends the notification lease held under the given token, expired or not, so another node can take it at once.
    /// Changes nothing else.
    /// </summary>
    /// <param name="leaseToken">The token of the take being released.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the lease was released; false, with nothing changed, when it is not held under the token.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct);

    /// <summary>Reads the notification lease while it is unexpired, by the store's clock. Changes nothing.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The lease; null when none is held, or the one held has expired.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct);

    /// <summary>
    /// Records <paramref name="rules"/> as the notification rules published by the node that holds the notification
    /// lease under the given token, at the store's time, in place of every rule published before. Checks the lease in
    /// the same atomic step as the write: while the lease is not held unexpired under the token, nothing changes.
    /// </summary>
    /// <param name="leaseToken">The token of the lease the publishing node holds.</param>
    /// <param name="rules">The rules it evaluates; none when it evaluates none.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the rules were recorded; false, with nothing changed, when the lease is not held under the token.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="leaseToken"/>, <paramref name="rules"/> or one of them is null.</exception>
    /// <exception cref="ArgumentException">A rule is not valid, or two share a name, ignoring case.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct);

    /// <summary>Reads the notification rules last published, from one consistent state. Changes nothing.</summary>
    /// <remarks>They stay recorded when their node's lease ends, until a node that takes it publishes its own.</remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The rules, with the node that published them and when; null when no rules were ever published.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct);

    /// <summary>
    /// Creates a notification delivery with no attempts, created and written at the store's time by the node that holds
    /// the notification lease under the given token. Checks the lease in the same atomic step as the write: while the
    /// lease is not held unexpired under the token, nothing changes.
    /// </summary>
    /// <remarks>
    /// It creates the delivery exactly as given, outside every cooldown: it opens, holds and counts towards none. A rule's
    /// firing goes through <see cref="CreateRuleNotificationDeliveryAsync"/>, which decides its state.
    /// </remarks>
    /// <param name="leaseToken">The token of the lease the writing node holds.</param>
    /// <param name="delivery">The delivery to create.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The delivery as created, with its id; null, with nothing changed, when the lease is not held under the token.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="delivery"/>, its rule or subject, or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The rule or subject is not text a store keeps, or the state is neither pending nor suppressed.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct);

    /// <summary>
    /// Writes the state and attempts of a <see cref="NotificationDeliveryState.Pending"/> delivery, at the store's time,
    /// as written by the node that holds the notification lease under the given token. Checks the lease and that the
    /// delivery is still pending in the same atomic step as the write: otherwise nothing changes.
    /// </summary>
    /// <remarks>
    /// A delivery that stays pending holds the cooldowns it was created in open. A delivery a rule's firing created
    /// Pending that is marked <see cref="NotificationDeliveryState.Failed"/> closes its subject's cooldown at once, so the
    /// next firing for the subject is not suppressed as its duplicate; it still counts towards its rule cooldown's cap.
    /// </remarks>
    /// <param name="leaseToken">The token of the lease the writing node holds.</param>
    /// <param name="update">The change.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The delivery as written; null, with nothing changed, when the lease is not held under the token, or the delivery is
    /// unknown or no longer pending.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="update"/> or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentException">The new state is suppressed or not defined, or the attempts are negative.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct);

    /// <summary>
    /// Reads the notification deliveries with an id greater than <paramref name="after"/>, in ascending id order, which is
    /// the order they were created in. Changes nothing.
    /// </summary>
    /// <param name="after">The id after which to read; 0 for the first.</param>
    /// <param name="maxCount">The most deliveries to read, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The deliveries; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="after"/> is negative, or <paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Stores a new job as a continuation of the job <see cref="NewJob.ParentId"/> names, with the condition given, and
    /// gives it a new id; or stores nothing when no job has that id. Reads the store's clock once and changes nothing but
    /// the new job, whose history it starts with one transition from no state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The parent's state decides the continuation's, as if the parent had just reached it (see the interface's
    /// remarks). A parent that has succeeded makes an OnSuccess or OnCompletion continuation <see cref="JobState.Enqueued"/>,
    /// reason <see cref="JobTransitionReason.ParentSucceeded"/>, and an OnFailure one <see cref="JobState.Cancelled"/>,
    /// reason <see cref="JobTransitionReason.ConditionNotMet"/>. A dead-lettered parent makes an OnFailure or OnCompletion
    /// continuation Enqueued, reason <see cref="JobTransitionReason.ParentDeadLettered"/>, and an OnSuccess one
    /// <see cref="JobState.Awaiting"/>. A cancelled parent makes it Cancelled, reason
    /// <see cref="JobTransitionReason.ParentCancelled"/>, whatever its condition. A parent in any other state makes it
    /// Awaiting. An awaiting continuation is recorded with reason <see cref="JobTransitionReason.Created"/>, and no worker
    /// claims it until its parent's outcome enqueues it.
    /// </para>
    /// <para>
    /// The read of the parent and the write are one atomic step against every member that changes or removes the parent,
    /// on any node: a continuation is never left awaiting behind a parent that has succeeded or been cancelled, nor behind
    /// a dead-lettered one when its condition is OnFailure or OnCompletion, and a parent deleted or removed by retention
    /// before the step is not found. A parent removed after it cancels the continuation, as the interface's remarks say.
    /// </para>
    /// <para>
    /// The job keeps the request's parent id, traceparent, tracestate, max attempts, retry delays, timeout, tags and
    /// parameters as <see cref="CreateJobAsync"/> does, and its condition as <see cref="JobInfo.ContinuationCondition"/>.
    /// Its correlation id is the parent's, read in the same atomic step, so every continuation carries the correlation id
    /// of the job it continues, wherever it is created; the request's <see cref="NewJob.CorrelationId"/> is stored only
    /// when the parent has none, as a job stored by an older version may. A unique key is
    /// decided as there, before the parent's state: when an active job holds it, nothing is stored and that job's id is
    /// returned as <see cref="JobCreationOutcome.Duplicate"/>, whatever the policy, since a continuation has no time to
    /// reschedule. A continuation stored cancelled holds no key.
    /// </para>
    /// </remarks>
    /// <param name="job">
    /// The continuation, whose <see cref="NewJob.ParentId"/> is the job it continues; it has no time and no delay.
    /// </param>
    /// <param name="condition">Which outcome of the parent releases it.</param>
    /// <param name="node">The id of the node that creates it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the job is stored, its id as <see cref="JobCreationOutcome.Created"/> with the state it was stored in;
    /// otherwise the id of the active job that holds its unique key, as <see cref="JobCreationOutcome.Duplicate"/>. Null,
    /// with nothing stored, when the store has no job with the parent's id.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or <paramref name="job"/> has no parent id, or has a time or a delay.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="condition"/> is not <see cref="ContinuationCondition.OnSuccess"/>,
    /// <see cref="ContinuationCondition.OnFailure"/> or <see cref="ContinuationCondition.OnCompletion"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">The store cannot keep something the job asks for; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct);

    /// <summary>
    /// Stores a chain of new jobs in one atomic step: the first <see cref="JobState.Enqueued"/>, and each later one as an
    /// <see cref="ContinuationCondition.OnSuccess"/> continuation of the one before it, <see cref="JobState.Awaiting"/>,
    /// with that job as its parent id. Either the whole chain is stored or none of it. Reads the store's clock once and
    /// changes nothing but the new jobs, each of whose histories it starts with one transition from no state, reason
    /// <see cref="JobTransitionReason.Created"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No reader sees part of a chain, and no worker claims its first job before the later ones are stored. A call whose
    /// outcome is unknown may have stored the whole chain; repeating it can store a second one unless its steps have
    /// unique keys.
    /// </para>
    /// <para>
    /// Each step's unique key is decided as by <see cref="CreateJobAsync"/>, in the chain's order, against the active jobs
    /// and the steps before it. When a step's key is held and its policy is <see cref="DuplicatePolicy.Error"/>, nothing at
    /// all is stored. Under any other policy that step is not stored, and the next step continues the job that holds the
    /// key in its place, so the rest of the chain waits for that job; a chain step has no time to reschedule.
    /// </para>
    /// <para>
    /// The first job keeps the request's parent id, the job whose execution creates the chain, and is no continuation.
    /// Every job keeps its traceparent, tracestate, max attempts, retry delays, timeout, unique key, tags and parameters as
    /// <see cref="CreateJobAsync"/> does. The first job keeps its correlation id too; each later step is stored with the
    /// correlation id of the job it continues, the step before it or the active job that holds that step's unique key in
    /// its place, and with its own <see cref="NewJob.CorrelationId"/> only when that job has none. So every step of a chain
    /// whose first step was created carries the first step's correlation id.
    /// </para>
    /// </remarks>
    /// <param name="steps">The jobs, in chain order, at least one; none has a time or a delay, and none after the first has a parent id.</param>
    /// <param name="node">The id of the node that creates them.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// One creation for each step, in order, once the chain is stored: <see cref="JobCreationOutcome.Created"/> with the
    /// state it was stored in, or <see cref="JobCreationOutcome.Duplicate"/> with the id of the job that holds its key.
    /// When a step under DuplicatePolicy.Error found its key held, the list ends at that step, whose creation is Duplicate
    /// with the holder's id; nothing was stored, so no id of an earlier Created entry names a job.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="steps"/>, a step or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id; <paramref name="steps"/> is empty; or a step has a time or a delay,
    /// or a step after the first has a parent id.
    /// </exception>
    /// <exception cref="NotSupportedException">The store cannot keep something a step asks for; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct);

    /// <summary>
    /// Stores a new job exactly as <see cref="CreateJobAsync"/> does, with the same unique-key, schedule, history and
    /// outcome rules, but through the application's open <paramref name="transaction"/>: the job and its history exist,
    /// and workers can see or claim it, only once that transaction commits. A rollback leaves nothing, and no worker is
    /// woken by a job whose transaction rolls back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store never commits, rolls back or disposes the transaction: the application does. While the transaction is
    /// open, a unique key it took is held against other creates, which wait for the transaction to end; they find the job
    /// as the key's holder once it commits, and the key free once it rolls back.
    /// </para>
    /// <para>
    /// Every error the database raises inside the transaction aborts it, as PostgreSQL does, and the application rolls it
    /// back. A transaction the store cannot write through is rejected before anything is written through it, and is left
    /// usable.
    /// </para>
    /// <para>
    /// Only a store whose capabilities include <see cref="StoreCapabilities.TransactionalEnqueue"/> implements it; any
    /// other throws <see cref="NotSupportedException"/>.
    /// </para>
    /// </remarks>
    /// <param name="job">The job to store.</param>
    /// <param name="transaction">The application's open transaction, on a connection to the store's own database.</param>
    /// <param name="node">The id of the node that creates it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The job's id as <see cref="JobCreationOutcome.Created"/>, stored once the transaction commits; otherwise the id of
    /// the active job that holds its unique key, and what the call did to it, as <see cref="CreateJobAsync"/> returns it.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/>, <paramref name="transaction"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id; or the store cannot write through <paramref name="transaction"/>:
    /// it is not of the store's provider, it has completed (committed, rolled back or disposed) or its connection is not
    /// open, or its connection is to a database other than the store's. Nothing was written, and the transaction is left
    /// usable.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The store's current time plus the delay is not a representable time.</exception>
    /// <exception cref="NotSupportedException">
    /// The store's capabilities do not include <see cref="StoreCapabilities.TransactionalEnqueue"/>, or it cannot keep
    /// something the job asks for; nothing was stored.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct);

    /// <summary>
    /// Sets or removes a concurrency key's Max for every node sharing the store: the most jobs with the key that a claim
    /// lets be <see cref="JobState.Processing"/> at once (see <see cref="ClaimJobAsync"/>). Changes nothing else.
    /// </summary>
    /// <remarks>
    /// A key need not be held by any job. A Max lowered below the jobs already processing with the key stops no job: new
    /// claims with the key wait until fewer than the Max are processing. A key without a Max admits one at a time.
    /// </remarks>
    /// <param name="key">The concurrency key, compared ordinally.</param>
    /// <param name="max">The Max, at least 1; null to remove it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the Max changed; false when it already was as asked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not a key every store can keep (see <see cref="NewJob"/>).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct);

    /// <summary>
    /// Sets, replaces or removes a rate-limit key's rate limit for every node sharing the store: the most starts with
    /// the key in one window (see <see cref="ClaimJobAsync"/>). Changes nothing else.
    /// </summary>
    /// <remarks>
    /// Starts are recorded only while the key has a rate limit: one set where none was counts the starts from then on,
    /// one replaced judges the following claims against the new limit, counting the starts already recorded, and removing
    /// one forgets the key's starts. No job already processing is stopped.
    /// </remarks>
    /// <param name="key">The rate-limit key, compared ordinally.</param>
    /// <param name="limit">The rate limit; null to remove it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the rate limit changed; false when it already was as asked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not a key every store can keep (see <see cref="NewJob"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct);

    /// <summary>
    /// Reads every key that has a concurrency Max or a rate limit, ordered by key (ordinal), from one consistent state.
    /// Changes nothing.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The settings as they are now.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct);

    /// <summary>
    /// Stores several new jobs as enqueued, each as <see cref="CreateJobAsync"/> stores one without a time, all in one
    /// atomic step that reads the store's clock once: every job the call creates is stored, or none is, and no reader or
    /// claimer ever sees some of them without the rest.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each created job is <see cref="JobState.Enqueued"/>, with the history <see cref="CreateJobAsync"/> starts, and the
    /// jobs enter Enqueued in the list's order, so a claim takes equal-priority jobs of one call in that order.
    /// </para>
    /// <para>
    /// A job whose unique key an active job holds is not created; its result is that job's id as
    /// <see cref="JobCreationOutcome.Duplicate"/>, and the holder is left as it was, whatever the policy, since nothing is
    /// scheduled for <see cref="DuplicatePolicy.ReplaceSchedule"/> to move. The rest of the call is stored. But when any
    /// such job's policy is <see cref="DuplicatePolicy.Error"/>, the call stores nothing and throws
    /// <see cref="DuplicateJobException"/> for the first such job in the list. The check of the keys and the write are
    /// one atomic step against every other call, as in <see cref="CreateJobAsync"/>.
    /// </para>
    /// <para>
    /// One call is one round-trip to the store, however many jobs it has: a store must not split it into several writes.
    /// A store that cannot take a call of that size fails it whole, storing nothing. A call
    /// whose outcome is unknown, such as one that timed out, may have stored all of its jobs, never only some; repeating
    /// it can store them twice unless they have unique keys.
    /// </para>
    /// <para>
    /// A store that cannot keep something a job asks for throws <see cref="NotSupportedException"/> and stores nothing.
    /// </para>
    /// </remarks>
    /// <param name="jobs">The jobs to store, in order; none with a time or a delay.</param>
    /// <param name="node">The id of the node that creates them.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// One result per job, in the list's order: the new job's id as <see cref="JobCreationOutcome.Created"/>, or the id of
    /// the active job that holds its unique key as <see cref="JobCreationOutcome.Duplicate"/>. An empty list for an empty list.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobs"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or a job is null, has a time or a delay, or has the same unique key
    /// (compared ordinally) as another job of the list; nothing was stored.
    /// </exception>
    /// <exception cref="DuplicateJobException">
    /// An active job holds the unique key of a job whose policy is <see cref="DuplicatePolicy.Error"/>; nothing was stored
    /// or changed.
    /// </exception>
    /// <exception cref="NotSupportedException">The store cannot keep something a job asks for; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct);

    /// <summary>
    /// Marks a job succeeded as <see cref="MarkJobSucceededAsync"/> does, continuations included, and in the same atomic
    /// step stores the run's result, or the mark that it was dropped for size, in place of any the job had. So the result
    /// can be read (<see cref="GetJobResultAsync"/>) from the moment the job reads as succeeded.
    /// </summary>
    /// <remarks>
    /// A run whose lease was taken over, by another token or because the job is no longer processing, changes nothing
    /// and stores no result. Only a store that reports <see cref="StoreCapabilities.ResultStorage"/> is asked to keep one.
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run succeeded.</param>
    /// <param name="node">The id of the node that ran it.</param>
    /// <param name="parameters">As for <see cref="MarkJobSucceededAsync"/>.</param>
    /// <param name="result">The run's result, or the mark that it was dropped for size.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the job is marked, the continuations the call resolved, possibly none; null, with nothing changed, when it is
    /// unknown, not processing, or held under another token.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="parameters"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id, or a parameter's key or value is not one every store can keep.
    /// </exception>
    /// <exception cref="NotSupportedException">The store does not keep results.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct);

    /// <summary>
    /// Reads what the job's last success stored: its result, or the mark that it was dropped for size. Changes nothing.
    /// A result is part of its job: it goes when the job is deleted or removed by retention, a requeue clears it, and the
    /// next success replaces it.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The stored result or mark; null when no job has that id or it has none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Stores a batch in one atomic step: the batch with a new id, its member jobs <see cref="JobState.Enqueued"/> with the
    /// batch's id, and its batch continuations <see cref="JobState.Awaiting"/> with the batch's id, the condition given and
    /// no parent id. Either all of it is stored or none of it. Reads the store's clock once and changes nothing but the new
    /// batch and jobs, each of whose histories it starts with one transition from no state, reason
    /// <see cref="JobTransitionReason.Created"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No reader sees part of a batch, and no worker claims a member before the batch and all its jobs are stored. The
    /// batch is stored <see cref="BatchState.Open"/>, counting as its members the jobs created as members. A call whose
    /// outcome is unknown may have stored the whole batch; repeating it can store a second one unless its jobs have
    /// unique keys.
    /// </para>
    /// <para>
    /// Each job's unique key is decided as by <see cref="CreateJobAsync"/>, members first and then continuations, each in
    /// order, against the active jobs and the batch's earlier jobs. When a job's key is held and its policy is
    /// <see cref="DuplicatePolicy.Error"/>, nothing at all is stored. Under any other policy that job is not created and is
    /// no member, and the batch waits only for the members it created; no job of a batch has a time to reschedule. When no
    /// member is created, the batch is stored <see cref="BatchState.Succeeded"/> and its continuations
    /// <see cref="JobState.Enqueued"/>, each with one transition from no state, reason
    /// <see cref="JobTransitionReason.BatchSucceeded"/>.
    /// </para>
    /// <para>
    /// Every job keeps the request's parent id (a member's is the job whose execution creates the batch; a continuation
    /// has none), traceparent, tracestate, max attempts, retry delays, timeout, unique key, tags, correlation id and
    /// parameters as <see cref="CreateJobAsync"/> does. A batch continuation continues no job, so it keeps the request's
    /// correlation id.
    /// </para>
    /// </remarks>
    /// <param name="batch">The batch: its name, at least one member, and its continuations.</param>
    /// <param name="node">The id of the node that creates it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// Once the batch is stored, its id and state, and one creation for each member and each continuation, in order:
    /// <see cref="JobCreationOutcome.Created"/> with the state it was stored in, or <see cref="JobCreationOutcome.Duplicate"/>
    /// with the id of the job that holds its key. When a job under DuplicatePolicy.Error found its key held, the batch id
    /// and state are null, and the lists end at that job, members first, whose creation is Duplicate with the holder's id;
    /// nothing was stored, so no id of an earlier Created entry names a job.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="batch"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="node"/> is not a valid node id; <paramref name="batch"/> has no member; or a member or continuation
    /// has a time or a delay, or a continuation has a parent id.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A continuation's condition is not <see cref="ContinuationCondition.OnBatchSucceeded"/> or
    /// <see cref="ContinuationCondition.OnBatchCompleted"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">The store cannot keep something a job asks for; nothing was stored.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct);

    /// <summary>Reads a batch. Changes nothing.</summary>
    /// <param name="batchId">The batch's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The batch as it is now; null when the store has no batch with that id, also once it was removed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="batchId"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct);

    /// <summary>
    /// Removes finished batches with their stored members: a <see cref="BatchState.Completed"/> or
    /// <see cref="BatchState.Succeeded"/> batch every one of whose stored members has been
    /// <see cref="JobState.Succeeded"/>, <see cref="JobState.Cancelled"/> or <see cref="JobState.DeadLettered"/> for longer
    /// than the retention given for that state, measured as <see cref="RemoveExpiredJobsAsync"/> measures it; a batch with
    /// no stored member left qualifies. Each batch is removed in one atomic step with those members, each as
    /// <see cref="DeleteJobAsync"/> removes a job, however many it has. Reads the store's clock once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An open batch is never removed. A member deleted or removed before is skipped, and a member requeued keeps its
    /// batch until it has finished again and its retention has passed since. Batch continuations are no members and are
    /// never removed with their batch; one that is enqueued or finished keeps its batch id.
    /// </para>
    /// <para>
    /// In the same step as a batch's removal, the awaiting continuations of its removed members are cancelled with reason
    /// <see cref="JobTransitionReason.ParentRemoved"/>, its awaiting batch continuations with reason
    /// <see cref="JobTransitionReason.BatchRemoved"/>, and those below either with reason ParentCancelled.
    /// </para>
    /// <para>
    /// Batches are removed whole, lowest id first, while the members removed stay within <paramref name="maxCount"/> and
    /// no more than maxCount batches are removed; a call removes at least one batch when one qualifies, however many
    /// members it has. A store may leave for a later call a batch that another write is changing at that moment, such as
    /// one whose member is being requeued, and then goes on to the next batches that qualify. Callers on any number of
    /// nodes at once remove each batch exactly once. A call that fails or is cancelled after it started may have removed
    /// some batches, and calling again removes the rest.
    /// </para>
    /// </remarks>
    /// <param name="succeededRetention">How long a succeeded member is kept; positive.</param>
    /// <param name="cancelledRetention">How long a cancelled member is kept; positive.</param>
    /// <param name="deadLetteredRetention">How long a dead-lettered member is kept; positive.</param>
    /// <param name="maxCount">The most members, and the most batches, one call removes, at least 1.</param>
    /// <param name="node">The id of the node that removes them, recorded on the transitions of the continuations it cancels.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The batches this call removed, lowest id first, each with its members and what its removal cancelled; possibly none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A retention is not positive, or <paramref name="maxCount"/> is less than 1.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct);

    /// <summary>
    /// Reads the <see cref="NotificationDeliveryState.Pending"/> deliveries that are due, whose
    /// <see cref="NotificationDelivery.NextAttemptAt"/> is at or before the store's time, earliest due first and then by
    /// id. Reads the store's clock once and changes nothing.
    /// </summary>
    /// <param name="maxCount">The most deliveries to read, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The due deliveries; possibly none.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct);

    /// <summary>
    /// Creates a pending test delivery for the published notification rule named <paramref name="rule"/>, due at once,
    /// with subject <c>test</c> and no attempts, at the store's time, unless a pending test delivery for that rule exists:
    /// then it changes nothing and returns that one. Needs no notification lease, so any node's dashboard can request a
    /// test; the lease holder sends it. Two calls at once for one rule create at most one delivery. A test delivery is
    /// outside every cooldown: it opens, holds and counts towards none.
    /// </summary>
    /// <param name="rule">The rule's name, exactly as published.</param>
    /// <param name="node">The id of the requesting node, recorded as the delivery's node.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The pending test delivery, created or found; null, with nothing changed, when no published rule has that name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rule"/> or <paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a valid node id.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct);

    /// <summary>
    /// Reads the latest notification deliveries, newest first by id, of every state or only of <paramref name="state"/>.
    /// Changes nothing.
    /// </summary>
    /// <param name="state">The state to read; null for every state.</param>
    /// <param name="maxCount">The most deliveries to read, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The deliveries; possibly none.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct);

    /// <summary>
    /// Adds a tag to a job its handler is running, for <see cref="JobContext.AddTagAsync"/>: while the job is
    /// <see cref="JobState.Processing"/> under <paramref name="leaseToken"/>, stores the tag on it, after its other tags,
    /// and files the job under it in <see cref="IJobIndex.TagIndex"/>, in one atomic step. A tag the job already carries
    /// changes nothing. Records no transition, reads no clock and changes nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tag stays whatever the attempt's outcome: a later failure, retry, dead-letter or requeue keeps it, and it goes
    /// only with the job, when it is deleted or removed by retention. The check of the job's state, lease and tag count
    /// and the write are one atomic step against every other call, so a job never carries more than
    /// <see cref="NewJob.MaxTagCount"/> tags, and repeating a call whose outcome is unknown is harmless.
    /// </para>
    /// <para>
    /// The tag is checked as <see cref="NewJob.Tags"/> are: <c>key</c> or <c>key:value</c>, 1 to
    /// <see cref="NewJob.MaxTagLength"/> characters with at most one ':', a key and a value that are not empty, no control
    /// character, and no white space at either end or next to the ':'.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run adds the tag.</param>
    /// <param name="tag">The tag.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// True once the job carries the tag, also when it already did; false, with nothing changed, when the job is unknown,
    /// not processing, or held under another token.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="tag"/> is not a valid tag, or the job is held under <paramref name="leaseToken"/>, already carries
    /// <see cref="NewJob.MaxTagCount"/> tags and the tag is new; nothing was changed. The message never quotes the tag.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct);

    /// <summary>
    /// Creates the delivery of a rule's firing for a subject, with no attempts, created and written at the store's time by
    /// the node that holds the notification lease under the given token, and decides its state. Reads the store's clock
    /// once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The delivery is <see cref="NotificationDeliveryState.Suppressed"/> as a duplicate while the subject cooldown of the
    /// rule and subject is open; else Suppressed by the cap, <see cref="NotificationDelivery.IsCapped"/>, while the rule's
    /// cooldown is open and <see cref="NotificationFiring.MaxDeliveriesPerCooldown"/> deliveries were already created
    /// Pending in it; else <see cref="NotificationDeliveryState.Pending"/>, due at once. A Pending one opens the subject
    /// cooldown for <see cref="NotificationFiring.Cooldown"/>, opens a rule cooldown of that length when none is open (an
    /// open one is never restarted), and counts towards the open rule cooldown's cap. A suppressed one opens and extends
    /// nothing.
    /// </para>
    /// <para>
    /// A subject cooldown is open while the delivery that opened it is pending, or is sent and its end is after the
    /// store's time; a failed one closes it. A rule cooldown is open while its end is after the store's time or a delivery
    /// created Pending in it is still pending; a failed delivery still counts towards its cap. At its end a cooldown is
    /// closed. Rules and subjects compare ordinally. Test deliveries and digests are outside every cooldown.
    /// </para>
    /// <para>
    /// The lease check, the decision, the cooldowns it opens and the write are one atomic step against every other
    /// lease-checked write, so two firings at once for one rule never both see room, and a new lease holder sees the
    /// cooldowns its predecessor opened.
    /// </para>
    /// </remarks>
    /// <param name="leaseToken">The token of the lease the writing node holds.</param>
    /// <param name="firing">The rule's firing.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The delivery as created, with its id, state and whether the cap suppressed it; null, with nothing changed, when the
    /// lease is not held under the token.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="firing"/>, its rule or subject, or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The rule or subject is not text a store keeps, the cooldown is not more than zero and at most
    /// <see cref="NotificationRule.MaxDuration"/>, or the cap is less than 1.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct);

    /// <summary>
    /// Ends every rule cooldown that has ended: its end is at or before the store's time and no delivery created Pending
    /// in it is still pending. For each one in which the cap suppressed deliveries it creates one pending digest for the
    /// rule, due at once, with no attempts and subject <see cref="NotificationDelivery.DigestSubject"/>, saying how many
    /// the cap suppressed and for which subjects; one in which nothing was capped ends without a digest. Reads the store's
    /// clock once, and covers every rule, store-wide.
    /// </summary>
    /// <remarks>
    /// The lease check, the ends and the digests are one atomic step against every other lease-checked write, so a rule
    /// cooldown gets at most one digest. A digest is outside every cooldown: it is never suppressed and never counted.
    /// </remarks>
    /// <param name="leaseToken">The token of the lease the writing node holds.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The digests created, in the order their rule cooldowns were opened; possibly none. Null, with nothing changed, when
    /// the lease is not held under the token.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct);

    /// <summary>
    /// Adds lines its handler logged to a job's captured log: while the job is <see cref="JobState.Processing"/> under
    /// <paramref name="leaseToken"/>, stores the lines in order, after the log's earlier ones, as long as each fits under
    /// <see cref="JobLogAppend.Limit"/>. Records no transition, reads no clock and changes nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A line fits while the log's stored size plus its <see cref="JobLogLine.Size"/> is at most the limit. The first line
    /// that does not fit, and every line after it, is dropped, and the log is marked truncated; with
    /// <see cref="JobLogAppend.Truncated"/> it is marked after the lines that were stored, also when none was given. Once
    /// marked, the log stores no further line, so its lines are always an unbroken run from the first one written, with
    /// the mark at the cut.
    /// </para>
    /// <para>
    /// The log is the job's across every attempt: the limit counts the lines of all of them, and a requeue keeps them. The
    /// check of the job's state and lease and the write are one atomic step against every other call, so appends from
    /// several writers at once never take the log past the limit.
    /// </para>
    /// </remarks>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run wrote the lines.</param>
    /// <param name="append">The lines, whether the writer dropped any after them, and the log's limit.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// <see cref="JobLogAppendOutcome.Appended"/> when every line is stored and the log is not marked truncated;
    /// <see cref="JobLogAppendOutcome.Truncated"/> when the log is now marked truncated, whether this call marked it or it
    /// already was; <see cref="JobLogAppendOutcome.NotHeld"/>, with nothing changed, when the job is unknown, not
    /// processing, or held under another token.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The lines are null, or a line is null or not one every store can keep (<see cref="JobLogLine"/> states the rules);
    /// nothing was stored. The message never quotes a line's text.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="JobLogAppend.Limit"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct);

    /// <summary>
    /// Reads a job's captured log, from every attempt, in the order its lines were written. Changes nothing.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The log, with no lines and not truncated for a job none was captured for; null when the store has no job with that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Stores a job's progress, for <see cref="JobContext.ReportProgressAsync"/>: while the job is
    /// <see cref="JobState.Processing"/> under <paramref name="leaseToken"/>, replaces its <see cref="JobInfo.Progress"/>
    /// with the fraction, the message, the job's current attempt and the store's time, in one atomic step. A report
    /// replaces the whole progress, so one without a message leaves none. Records no transition and changes nothing else.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="leaseToken">The token of the claim whose run reports the progress.</param>
    /// <param name="fraction">How much of the work is done, from 0 to 1.</param>
    /// <param name="message">What the handler is doing, at most <see cref="JobProgress.MaxMessageLength"/> characters; possibly empty; null for none.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True once the progress is stored; false, with nothing changed, when the job is unknown, not processing, or held under another token.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fraction"/> is NaN, infinite or outside 0 to 1.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is longer than <see cref="JobProgress.MaxMessageLength"/>, or holds a NUL character or an
    /// unpaired surrogate. The message never quotes it.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct);

    /// <summary>
    /// Evaluates a rule for the node that holds the notification lease under the given token: finds what the rule fires
    /// for now and creates its deliveries, each decided as <see cref="CreateRuleNotificationDeliveryAsync"/> decides one,
    /// with the rule's name, the subject, the rule's <see cref="NotificationRule.Cooldown"/> and the evaluation's
    /// <see cref="NotificationEvaluation.MaxDeliveriesPerCooldown"/>. Reads every namespace of the store, as the
    /// notification lease, cooldowns and deliveries are the whole store's: one lease holder alerts for every application
    /// that shares the store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="NotificationTrigger.DeadLettered"/>, <see cref="NotificationTrigger.RepeatedFailures"/>,
    /// <see cref="NotificationTrigger.RecurringLate"/> (an occurrence missed or started late) and
    /// <see cref="NotificationTrigger.NodeLost"/> watch events, each of which happens once. Their rule is known by its
    /// version: its name, trigger, threshold and tolerance, compared exactly; its channel, template, window and cooldown
    /// are not part of it. An evaluation of a version the store has no record of records it, starting at the store's
    /// present, and creates nothing: every event the store recorded before is before its start, and is never alerted by
    /// that version (<see cref="NotificationEvaluationResult.Started"/>). An evaluation of a recorded version reads its
    /// events after the point it reached, oldest first, at most <see cref="NotificationEvaluation.MaxFirings"/> of each
    /// kind it watches, and moves that point past every one it read. For each, unless the event is already marked
    /// delivered for the rule's name, by any version, it creates the delivery and marks the event delivered for that name,
    /// so a name alerts an event at most once whichever node or version evaluates it; the mark stays when the delivery is
    /// suppressed. A version that comes back after an edit or a removal alerts what happened while it was away. An event
    /// whose job was removed (by retention or a delete) before an evaluation found it is not alerted.
    /// </para>
    /// <para>
    /// The events: every transition into <see cref="JobState.DeadLettered"/>, the job's id as the subject; every
    /// failed attempt, a transition with reason <see cref="JobTransitionReason.Failed"/>,
    /// <see cref="JobTransitionReason.AttemptsExhausted"/>, <see cref="JobTransitionReason.RetryDeclined"/>,
    /// <see cref="JobTransitionReason.PermanentFailure"/>, <see cref="JobTransitionReason.Timeout"/> or
    /// <see cref="JobTransitionReason.InlineFailure"/>, whose attempt number is the rule's threshold, the job's id as the
    /// subject (a lease expiry, a release at shutdown and a cancellation end no failed attempt, and a requeue starts the
    /// count again); every record of missed instants (<see cref="GetRecurringMissesAsync"/>), and every occurrence whose
    /// job was created more than the rule's tolerance after the occurrence's due time, the recurring job's name as the
    /// subject; and every node whose latest heartbeat is at least the evaluation's
    /// <see cref="NotificationEvaluation.NodeLostAfter"/> old and that recorded no clean stop after it
    /// (<see cref="RecordNodeStoppedAsync"/>), the node's id as the subject, once per heartbeat it went silent after. Only
    /// nodes that send heartbeats, worker nodes, can be reported lost.
    /// </para>
    /// <para>
    /// <see cref="NotificationTrigger.FailureRate"/>, <see cref="NotificationTrigger.QueueDepth"/>,
    /// <see cref="NotificationTrigger.ThrottleStarved"/> and RecurringLate's occurrences that have not started watch
    /// conditions, read again at every evaluation, which fire for each subject they hold for: a job name whose failed
    /// attempts are more than the threshold, a fraction, of its ended attempts (succeeded or failed) in the rule's window;
    /// a queue with more Enqueued jobs than the threshold, in every namespace, whether the queue is paused or not; a
    /// throttle key that is at its limit (a concurrency key with as many processing jobs as its Max, a rate-limit key
    /// with as many starts in its window as its limit) while a job held back by it, in a queue that is not paused, has
    /// waited Enqueued longer than the tolerance, which nothing does while the maintenance pause is on; and a recurring job
    /// that is not paused or orphaned whose next run, or one of whose waiting occurrences, is due more than the tolerance
    /// before the store's time. A condition records nothing for a subject whose cooldown is open, or that the cap already
    /// suppressed in the rule's open rule cooldown, so a lasting condition is alerted again once per cooldown, and again at
    /// once after a delivery fails. The subjects are read in a stable order, at most MaxFirings of them that are not
    /// skipped. RecurringLate's condition is evaluated after its events by every evaluation but the one that records the
    /// version, whether or not that evaluation stopped at MaxFirings for its events.
    /// </para>
    /// <para>
    /// The lease check, the reads, the deliveries, the marks and the version's progress are one atomic step against every
    /// other lease-checked write, so a holder that lost the lease while it evaluated changes nothing, and two evaluations
    /// never deliver one event twice for a name.
    /// </para>
    /// </remarks>
    /// <param name="leaseToken">The token of the lease the evaluating node holds.</param>
    /// <param name="evaluation">The rule and the node's settings.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// What the evaluation did: whether it started the rule's version, the deliveries it created in creation order, and
    /// whether it stopped at MaxFirings with more to read. Null, with nothing changed, when the lease is not held under
    /// the token.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="evaluation"/>, its rule or <paramref name="leaseToken"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The rule is not valid, the cap is less than 1, NodeLostAfter is not more than zero and at most
    /// <see cref="NotificationRule.MaxDuration"/>, or MaxFirings is not from 1 to
    /// <see cref="NotificationEvaluation.MaxFiringsLimit"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct);

    /// <summary>
    /// Records, by the store's clock, that the node stopped cleanly, so a rule that watches nodes does not report it lost;
    /// its next heartbeat (<see cref="RecordHeartbeatAsync"/>) clears the record. Does nothing for a node the store has no
    /// record of.
    /// </summary>
    /// <param name="node">The id of the node that stopped.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="node"/> is not a node id every store can keep.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task RecordNodeStoppedAsync(string node, CancellationToken ct);

    /// <summary>
    /// Stores a dashboard API key's record, <see cref="ApiKeyState.Active"/>, in the store's namespace: its name, scope,
    /// key hash, creator, dashboard, creation time and expiry exactly as given. The key itself never reaches the store.
    /// </summary>
    /// <remarks>
    /// A name and a key hash are each held by one key of the namespace, whatever its state and whichever dashboard it
    /// was created on: a revoked or expired key keeps both, so "apikey:" and a name always mean the one key. The
    /// dashboard is kept, not checked against other keys; the dashboard decides from it where the key authenticates.
    /// The check and the write are one atomic step against every other call, so of several calls with one name or one
    /// hash, from any nodes, exactly one stores its key. Keys are never removed, also not by retention.
    /// </remarks>
    /// <param name="key">The key's record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the key was stored; false when the namespace holds a key with its name or its hash, and nothing changed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or one of its texts is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The scope is not view or operate.</exception>
    /// <exception cref="ArgumentException">
    /// The name, the key hash, the creator or the dashboard is not valid (<see cref="NewApiKey"/>), or the expiry is not
    /// later than the creation time. The message never quotes them.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct);

    /// <summary>
    /// Reads the dashboard API key of the store's namespace whose key hash is <paramref name="keyHash"/>, compared
    /// ordinally, in any state. Changes nothing, so a call made after a revocation or a mark returned reads it.
    /// </summary>
    /// <param name="keyHash">The SHA-256 hash of the key's text, as <see cref="NewApiKey.KeyHash"/> describes it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The key's record; null when the namespace holds no key with that hash.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="keyHash"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="keyHash"/> is not <see cref="NewApiKey.KeyHashLength"/> lowercase hexadecimal digits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct);

    /// <summary>
    /// Reads every dashboard API key of the store's namespace, in every state, ordered by name, compared ordinally, from
    /// one consistent state. Changes nothing.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The keys' records; empty when there are none.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct);

    /// <summary>
    /// Reads one page of the dashboard API keys of the store's namespace created on one dashboard, in every state: those
    /// whose <see cref="ApiKeyInfo.Dashboard"/> is <paramref name="dashboard"/> exactly and whose name follows
    /// <paramref name="after"/>, ascending by name, compared ordinally, at most <paramref name="maxCount"/> of them.
    /// Changes nothing.
    /// </summary>
    /// <remarks>
    /// The read costs one page however many keys the namespace holds, of this dashboard or any other: no other
    /// dashboard's key is read, so neither a page nor its last name reveals one. While a caller pages through, passing the
    /// last name of each page as <paramref name="after"/>, a key is returned exactly once, as keys are never removed; one
    /// created meanwhile may or may not be.
    /// </remarks>
    /// <param name="dashboard">The dashboard's path, as <see cref="NewApiKey.Dashboard"/> holds it.</param>
    /// <param name="after">The name the page starts after, or null for the first page. It need not be a key's.</param>
    /// <param name="maxCount">The most keys to read, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The keys' records; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="dashboard"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="dashboard"/> is not a dashboard a key can be created on (<see cref="NewApiKey.Dashboard"/>), or
    /// <paramref name="after"/> is not a key name (<see cref="NewApiKey.Name"/>). The message never quotes either.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct);

    /// <summary>
    /// Reads the dashboard API key of the store's namespace named <paramref name="name"/>, in any state, by its name
    /// alone: a read whose cost does not grow with the keys stored. Changes nothing.
    /// </summary>
    /// <param name="name">The key's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The key's record; null when the namespace holds no key with that name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a key name (<see cref="NewApiKey.Name"/>); the message never quotes it.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct);

    /// <summary>
    /// Marks the dashboard API key named <paramref name="name"/> in the store's namespace <see cref="ApiKeyState.Revoked"/>
    /// when it is <see cref="ApiKeyState.Active"/>, whatever its expiry, and changes nothing else. A revoked or expired key
    /// stays as it was. The read and the write are one atomic step, so of several revocations of one key exactly one
    /// answers <see cref="ApiKeyRevocationOutcome.Revoked"/>, and a key marked expired at once is either revoked or expired,
    /// never both.
    /// </summary>
    /// <param name="name">The key's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What the call did.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a key name (<see cref="NewApiKey.Name"/>); the message never quotes it.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct);

    /// <summary>
    /// Marks every <see cref="ApiKeyState.Active"/> dashboard API key of the store's namespace whose expiry is at or
    /// before <paramref name="now"/> <see cref="ApiKeyState.Expired"/>, in one atomic step, and changes nothing else. A
    /// key that never expires is never marked, and neither is a revoked one. Running it again, from any node, marks only
    /// keys that expired since.
    /// </summary>
    /// <param name="now">The time to judge the expiries by: the calling node's clock, which also decides whether a key authenticates.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many keys the call marked.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Stores a node's metrics sample in the store's namespace, exactly as given, as one write. A sample with the node and
    /// <see cref="NodeSample.TakenAt"/>, at the store's time resolution, of one already stored changes nothing, so a
    /// write that is retried never stores a sample twice. Nothing else changes, so the call costs the same however many
    /// jobs and samples the store holds.
    /// </summary>
    /// <param name="sample">The sample.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentNullException"><paramref name="sample"/> or its node is null.</exception>
    /// <exception cref="ArgumentException">
    /// The node id is not one every store can keep, or only one of the worker's figures is given (<see cref="NodeSample"/>).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A figure is out of its range (<see cref="NodeSample"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct);

    /// <summary>
    /// Reads the metrics samples of the store's namespace taken at or after <paramref name="since"/>, of every node,
    /// ordered by node id, compared ordinally, and then by <see cref="NodeSample.TakenAt"/>. Changes nothing.
    /// </summary>
    /// <param name="since">The earliest time a sample returned was taken, judged against the time each node gave it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The samples, each as written, its time at the store's resolution; empty when there are none.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct);

    /// <summary>
    /// Reads the metrics samples <see cref="GetNodeSamplesAsync(DateTimeOffset, CancellationToken)"/> reads of the nodes
    /// named only, in its order. Changes nothing.
    /// </summary>
    /// <remarks>
    /// A node given more than once is read once; one with no sample adds none. A store reads each node's samples through
    /// what it keeps them by, so the read costs those nodes' samples since <paramref name="since"/>, not every node's; one
    /// that reads the window of every node and keeps the named nodes' says so in its documentation.
    /// </remarks>
    /// <param name="since">The earliest time a sample returned was taken, judged against the time each node gave it.</param>
    /// <param name="nodes">The ids of the nodes whose samples to read, at most 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The samples, each as written, its time at the store's resolution; empty when there are none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="nodes"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="nodes"/> holds more than 1000 ids, a null, or an id no store can keep. The message never quotes it.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct);

    /// <summary>
    /// Removes up to <paramref name="maxCount"/> metrics samples of the store's namespace taken before
    /// <paramref name="before"/>, and changes nothing else.
    /// </summary>
    /// <remarks>
    /// Callers on any number of nodes at once remove each such sample once, and never one taken at or after
    /// <paramref name="before"/>. A call that fails or is cancelled after it started may have removed some samples;
    /// calling again removes the rest. Which old samples a call removes first is the store's choice.
    /// </remarks>
    /// <param name="before">The time the samples removed were taken before, judged against the time each node gave it.</param>
    /// <param name="maxCount">The most samples to remove, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many samples the call removed; fewer than <paramref name="maxCount"/>, possibly none, when no more were that old.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct);

    /// <summary>
    /// Records a dashboard launch in the store's namespace, its fields exactly as given, under a new id greater than the
    /// id of every launch the namespace has had, then removes the namespace's launches other than the newest
    /// <paramref name="keep"/> by id, in one atomic step.
    /// </summary>
    /// <remarks>
    /// The record and the removal are one step against every other call, so of several calls at once from any nodes each
    /// gets an id of its own, and once they all returned the namespace holds no more than <paramref name="keep"/> launches,
    /// the newest. A launch never touches a job or a recurring job, and neither touches a launch: one outlives the job it
    /// names, which deletion and retention leave it. The launching node's clock gives the time, which the list shows.
    /// </remarks>
    /// <param name="launch">The launch.</param>
    /// <param name="keep">How many of the namespace's launches to keep, the newest, this one among them: 1 to <see cref="NewLaunch.MaxKeep"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The launch's id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="launch"/>, its job name or its launcher is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The kind is not one of <see cref="LaunchKind"/>, or <paramref name="keep"/> is less than 1 or more than
    /// <see cref="NewLaunch.MaxKeep"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The job name, the recurring job name or the launcher is not valid (<see cref="NewLaunch"/>), the job id or the
    /// recurring job name is missing for the kind or given for a kind that has none, or the job id is not of the form the
    /// store gives its jobs. The message never quotes them.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct);

    /// <summary>
    /// Reads the newest dashboard launches of the store's namespace, newest (highest id) first, from one consistent state.
    /// Changes nothing.
    /// </summary>
    /// <param name="maxCount">The most launches to read; 1 or more.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The launches; empty when there are none.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct);

    /// <summary>
    /// Reads one page of the tags in use in the store's namespace, each with how many jobs carry it and how many of those
    /// succeeded and how many were dead-lettered. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A tag is in use while it has at least one entry in the secondary index under <see cref="IJobIndex.TagIndex"/>, and
    /// its <see cref="TagSummary.Jobs"/> is that number of entries, the number <see cref="IJobIndex.CountAsync"/> gives.
    /// The counts are read when the call is made, over the jobs still stored, so deletion and retention lower them; a
    /// "key:value" tag is listed as the one tag it is.
    /// </para>
    /// <para>
    /// The page holds the tags after <see cref="TagSummaryPage.After"/>, at most <see cref="TagSummaryPage.Size"/> of them,
    /// in the store's own order, the same for every page and strict, so no two tags compare equal in it; stores need not
    /// agree with each other, as for <see cref="IJobIndex.QueryAsync"/>. A store reads each tag's counts from one
    /// consistent state where it can; one that reads them in several steps, so a job that changes state meanwhile may be
    /// counted by its state before or after, says so in its documentation. While a caller pages through, a tag in use the
    /// whole time is returned exactly once; one that comes into or goes out of use meanwhile may or may not be.
    /// </para>
    /// </remarks>
    /// <param name="page">Which page to read: the first, or the one after the <see cref="TagSummaryList.Next"/> of the page before.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The page's tags, and the cursor of the next page, null when no tag follows; no tags when none follows the cursor.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="page"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The page's <see cref="TagSummaryPage.After"/> is not a cursor the store gives. The message never quotes it.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct);

    /// <summary>
    /// Reads the throttle keys after <paramref name="after"/>, ascending by key (ordinal), each with its settings, the
    /// jobs holding it and the jobs waiting for it. Changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The keys listed are every key with a concurrency Max or a rate limit, as <see cref="GetThrottlesAsync"/> reads
    /// them, and every concurrency key that a <see cref="JobState.Processing"/> job of any namespace holds. Settings and
    /// <see cref="ThrottleKeyState.Running"/> are shared by every namespace, as throttles are;
    /// <see cref="ThrottleKeyState.Holders"/>, <see cref="ThrottleKeyState.Waiting"/> and
    /// <see cref="ThrottleKeyState.WaitingSince"/> are the store namespace's. A concurrency key with neither a setting nor
    /// a holder is not listed, however many jobs wait for it.
    /// </para>
    /// <para>
    /// A store reads each key from one consistent state where it can; one that reads it in several steps says so in its
    /// documentation. A store that passes over the jobs other sessions lock at that moment, so that a key held only by
    /// such a job can be missing from one read and <see cref="ThrottleKeyState.Running"/> can count fewer jobs than hold
    /// the key, says so in its documentation. While a caller pages through, passing the last key of each page as
    /// <paramref name="after"/>, a key listed the whole time is returned exactly once; one that comes or goes meanwhile
    /// may or may not be. A store may count <see cref="ThrottleKeyState.Waiting"/> and find
    /// <see cref="ThrottleKeyState.WaitingSince"/> among only the namespace's 10,000 longest-waiting enqueued jobs; one
    /// that does says so in its documentation.
    /// </para>
    /// </remarks>
    /// <param name="after">The key the page starts after, or null for the first page. It need not be listed.</param>
    /// <param name="maxCount">The most keys to read, 1 to 1000.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The keys; fewer than <paramref name="maxCount"/>, possibly none, when no more follow.</returns>
    /// <exception cref="ArgumentException"><paramref name="after"/> is not a key every store can keep (see <see cref="NewJob"/>).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1 or more than 1000.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct);
}
