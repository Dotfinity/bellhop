using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Bellhop.Telemetry;
using Bellhop.Throttling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Jobs;

internal sealed class JobClient(
    JobRegistry jobs,
    JobPayloads payloads,
    NodeStore node,
    NodeIdentity identity,
    JobContextAccessor running,
    JobEventDispatcher events,
    ContinuationReporter continuations,
    JobCompletions completions,
    TimeProvider time,
    BellhopTracing tracing,
    BellhopMetrics metrics,
    IOptions<BellhopOptions> bellhopOptions,
    BellhopRegistration bellhop,
    IServiceProvider services,
    CorrelationCapture correlation,
    IJobSerializer serializer,
    ILogger<JobClient> logger) : IJobClient
{
    // Each page is read, then requeued job by job, so a page holds no lock and a large set is never one transaction.
    private const int _bulkRequeuePageSize = 100;

    // The shortest wait between two reads of a job a completion wait watches.
    private static readonly TimeSpan _minWait = TimeSpan.FromMilliseconds(1);

    public Task<EnqueueResult> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, typeof(TJob), options, at: null, delay: null, parameters: null, ct);

    public Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, DateTimeOffset at, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, typeof(TJob), options, at, delay: null, parameters: null, ct);

    public Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, TimeSpan delay, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, typeof(TJob), options, at: null, delay, parameters: null, ct);

    /// <summary>
    /// Enqueues <paramref name="job"/>, or schedules it for <paramref name="at"/>, as its runtime type, as
    /// <see cref="EnqueueAsync{TJob}"/> and <see cref="ScheduleAsync{TJob}(TJob, DateTimeOffset, EnqueueOptions?, CancellationToken)"/>
    /// do, for the dashboard's launch page: the job is stored with the parameter <see cref="JobParameters.LaunchedByKey"/>
    /// holding <paramref name="launchedBy"/>, which enqueue middleware sees and may change.
    /// </summary>
    /// <param name="job">The job, of a registered type.</param>
    /// <param name="at">When it is due, or null to enqueue it now.</param>
    /// <param name="launchedBy">The principal name of the operator who launched it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentException">The serializer cannot write <paramref name="launchedBy"/>, or the job is not valid; nothing was stored.</exception>
    internal Task<EnqueueResult> LaunchAsync(object job, DateTimeOffset? at, string launchedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(launchedBy);
        var parameters = new JobParameters(serializer, JobParameters.None);
        parameters.Set(JobParameters.LaunchedByKey, launchedBy);
        return CreateAsync(job, job.GetType(), options: null, at, delay: null, parameters.TakeChanges(), ct);
    }

    public async Task<JobInfo?> GetAsync(JobId jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        var store = node.Get();
        return await ReadAsync(() => store.GetJobAsync(jobId, ct), jobId, ct).ConfigureAwait(false);
    }

    public async Task<T?> GetResultAsync<T>(JobId jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        var store = node.Get();
        var capabilities = await ReadAsync(() => store.GetCapabilitiesAsync(ct), jobId, ct).ConfigureAwait(false);
        if (!capabilities.HasFlag(StoreCapabilities.ResultStorage))
        {
            throw new NotSupportedException(
                $"The store {store.GetType().FullName} does not keep job results ({nameof(StoreCapabilities)}." +
                $"{nameof(StoreCapabilities.ResultStorage)}), so job {jobId}'s result cannot be read from it.");
        }

        var stored = await ReadAsync(() => store.GetJobResultAsync(jobId, ct), jobId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            var job = await ReadAsync(() => store.GetJobAsync(jobId, ct), jobId, ct).ConfigureAwait(false)
                ?? throw new JobNotFoundException(jobId);
            if (job.State != JobState.Succeeded)
            {
                throw new JobNotFinishedException(jobId, job.State);
            }

            // It may have succeeded between the two reads.
            stored = await ReadAsync(() => store.GetJobResultAsync(jobId, ct), jobId, ct).ConfigureAwait(false)
                ?? throw new JobResultNotStoredException(jobId);
        }

        if (stored.Json is not { } json)
        {
            throw new JobResultNotStoredException(jobId, stored.Size, bellhopOptions.Value.ResultSizeLimit);
        }

        return payloads.ReadResult<T>(jobId, json);
    }

    public async Task<JobInfo?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout), timeout, "The timeout must be zero or more, or Timeout.InfiniteTimeSpan to wait until the job finishes.");
        }

        var store = node.Get();
        ct.ThrowIfCancellationRequested();
        var poll = bellhopOptions.Value.PollInterval;
        var started = time.GetTimestamp();

        // Watched before the first read, so a finish between a read and the wait that follows it still wakes the wait.
        using var watch = completions.Start(jobId);
        while (true)
        {
            watch.Rearm();
            var job = await ReadAsync(() => store.GetJobAsync(jobId, ct), jobId, ct).ConfigureAwait(false);
            if (job is null or { State: JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled })
            {
                return job;
            }

            // Never longer than the poll interval, so no wait nears a timer's limit, however long the timeout.
            var wait = poll;
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                var remaining = timeout - time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return job;
                }

                wait = remaining < poll ? remaining : poll;
            }

            // A timer counts whole milliseconds, and one of none fires at once: a shorter wait would read the store in a
            // tight loop until the time passed.
            if (wait < _minWait)
            {
                wait = _minWait;
            }

            await WaitForSignalAsync(watch.Signalled, wait, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until <paramref name="signalled"/> completes or <paramref name="wait"/> passes on the node's clock.</summary>
    private async Task WaitForSignalAsync(Task signalled, TimeSpan wait, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(wait, time, stop.Token);
        await Task.WhenAny(signalled, delay).ConfigureAwait(false);

        // Ends the delay's timer when the signal came first.
        await stop.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>A read for a call about one job, whose failure is logged as GetAsync's is and thrown.</summary>
    private async Task<T> ReadAsync<T>(Func<Task<T>> read, JobId jobId, CancellationToken ct)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.JobReadFailed(logger, jobId, exception);
            throw;
        }
    }

    public async Task<JobState?> CancelAsync(JobId jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        var store = node.Get();
        JobCancellation? cancellation;
        try
        {
            cancellation = await store.CancelJobAsync(jobId, identity.Id, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.JobCancelFailed(logger, jobId, exception);
            throw;
        }

        if (cancellation is null)
        {
            return null;
        }

        await ReportCancellationAsync(cancellation, ct).ConfigureAwait(false);
        return cancellation.Job.State;
    }

    /// <summary>
    /// Logs and reports what a cancellation the store made changed: a job cancelled raises its event and reports its
    /// continuations; a processing job's recorded request is logged.
    /// </summary>
    private async Task ReportCancellationAsync(JobCancellation cancellation, CancellationToken ct)
    {
        var job = cancellation.Job;
        if (cancellation.Changed && job.State == JobState.Cancelled)
        {
            BellhopLog.JobCancelled(logger, job.Id, job.Name, cancellation.PreviousState, identity.Id);
            await events.CancelledAsync(
                new JobEvent { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = identity.Id }, ct).ConfigureAwait(false);
            await continuations.ReportAsync(cancellation.Continuations, ct).ConfigureAwait(false);
        }
        else if (cancellation.Changed)
        {
            BellhopLog.JobCancellationRequested(logger, job.Id, job.Name, job.LeaseOwner, job.Attempt);
        }
    }

    public async Task<bool> RequeueAsync(JobId jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        var store = node.Get();
        JobRequeue? requeue;
        try
        {
            requeue = await store.RequeueJobAsync(jobId, identity.Id, requiredState: null, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.JobRequeueFailed(logger, jobId, exception);
            throw;
        }

        if (requeue is not { Job: var job })
        {
            return false;
        }

        switch (requeue.Outcome)
        {
            case JobRequeueOutcome.Requeued:
                BellhopLog.JobRequeued(logger, job.Id, job.Name, requeue.PreviousState, identity.Id);
                return true;
            case JobRequeueOutcome.StateRefused:
                BellhopLog.JobRequeueRefused(logger, job.Id, job.Name, requeue.Outcome);
                throw new InvalidOperationException(
                    $"Job {job.Id} (\"{job.Name}\") is {job.State}, so it was not requeued and is unchanged: only a succeeded, " +
                    "dead-lettered or cancelled job can be requeued.");
            case JobRequeueOutcome.KeyHeld:
                BellhopLog.JobRequeueRefused(logger, job.Id, job.Name, requeue.Outcome);
                throw new InvalidOperationException(
                    $"Job {job.Id} (\"{job.Name}\") was not requeued and is unchanged: the active job {requeue.KeyHolderId} holds " +
                    "its unique key, and requeuing it would make a second active job with that key. Requeue it once that job " +
                    "has succeeded, been dead-lettered or been cancelled.");
            default:
                throw UnknownRequeueOutcome(store, requeue.Outcome);
        }
    }

    public async Task<DeadLetterRequeueResult> RequeueDeadLetteredAsync(DeadLetterFilter filter, CancellationToken ct = default) =>
        (await RequeueDeadLetteredAsync(filter, int.MaxValue, after: null, ct).ConfigureAwait(false)).Result;

    /// <summary>
    /// Requeues as <see cref="RequeueDeadLetteredAsync(DeadLetterFilter, CancellationToken)"/> does, but looks at no
    /// more than <paramref name="maxJobs"/> matching jobs, so one call's work is bounded. A call that stops at its bound
    /// gives the last id it looked at, and a call that starts after it goes on with the rest, past the jobs it skipped.
    /// </summary>
    /// <param name="filter">Which dead-lettered jobs to requeue; at least one criterion must be set.</param>
    /// <param name="maxJobs">The most matching jobs to look at, at least 1.</param>
    /// <param name="after">The id to start after: the <see cref="DeadLetterRequeueBatch.Next"/> of the call before; null to start at the first.</param>
    /// <param name="ct">Cancels the call.</param>
    internal async Task<DeadLetterRequeueBatch> RequeueDeadLetteredAsync(DeadLetterFilter filter, int maxJobs, JobId? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxJobs, 1);
        if (filter.FindProblem() is { } problem)
        {
            throw new ArgumentException($"The filter cannot be used, so nothing was requeued. {problem}", nameof(filter));
        }

        var store = node.Get();
        var names = filter.Name is not { } name ? null
            : jobs.TryResolve(name, out var registration) ? registration.StoredNames.ToArray()
            : [name];
        var query = new DeadLetterQuery(names, filter.Queue, filter.Tag, filter.DeadLetteredFrom, filter.DeadLetteredBefore);
        int requeued = 0, stateChanged = 0, keyHeld = 0;
        long remaining = maxJobs;
        var more = false;
        JobId? requeuing = null;
        try
        {
            IReadOnlyList<JobId> page;
            int pageSize;
            do
            {
                // At most one more than the bound leaves, which says whether matches remain past it.
                pageSize = (int)Math.Min(_bulkRequeuePageSize, remaining + 1);
                page = await store.QueryDeadLetteredJobsAsync(query, new JobIndexPage(pageSize, after), ct).ConfigureAwait(false);
                foreach (var id in page)
                {
                    if (remaining == 0)
                    {
                        more = true;
                        break;
                    }

                    requeuing = id;

                    // Required even of a store that keeps its contract: a page that does not move on would never end.
                    if (after is not null && string.CompareOrdinal(id.Value, after.Value) <= 0)
                    {
                        throw new InvalidOperationException(
                            $"The store {store.GetType().FullName} returned dead-lettered job {id} on the page after job {after}; " +
                            "it must return ids in ascending ordinal order after the page's start.");
                    }

                    var requeue = await store.RequeueJobAsync(id, identity.Id, JobState.DeadLettered, ct).ConfigureAwait(false);
                    switch (requeue?.Outcome)
                    {
                        case JobRequeueOutcome.Requeued:
                            requeued++;
                            break;
                        case null or JobRequeueOutcome.StateRefused:
                            stateChanged++;
                            break;
                        case JobRequeueOutcome.KeyHeld:
                            keyHeld++;
                            break;
                        case { } unknown:
                            throw UnknownRequeueOutcome(store, unknown);
                    }

                    after = id;
                    remaining--;
                    requeuing = null;
                }
            }
            while (!more && page.Count == pageSize);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.DeadLetterRequeueFailed(logger, identity.Id, requeued, stateChanged, keyHeld, requeuing?.Value ?? "none", exception);
            throw;
        }

        BellhopLog.DeadLettersRequeued(logger, identity.Id, requeued, stateChanged, keyHeld);
        return new DeadLetterRequeueBatch(new DeadLetterRequeueResult(requeued, stateChanged, keyHeld), more ? after : null);
    }

    public async Task<bool> DeleteAsync(JobId jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        var store = node.Get();
        JobDeletion? deletion;
        try
        {
            deletion = await store.DeleteJobAsync(jobId, identity.Id, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.JobDeleteFailed(logger, jobId, exception);
            throw;
        }

        if (deletion is not { Job: var job })
        {
            return false;
        }

        if (job.State == JobState.Processing)
        {
            BellhopLog.JobDeleteRefused(logger, job.Id, job.Name);
            throw new InvalidOperationException(
                $"Job {job.Id} (\"{job.Name}\") is processing, so it was not deleted and is unchanged. Cancel it first with " +
                $"{nameof(IJobClient)}.{nameof(CancelAsync)}, and delete it once it has left processing.");
        }

        await ReportDeletionAsync(deletion, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Logs a job the store removed and reports its continuations.</summary>
    private async Task ReportDeletionAsync(JobDeletion deletion, CancellationToken ct)
    {
        BellhopLog.JobDeleted(logger, deletion.Job.Id, deletion.Job.Name, deletion.Job.State, identity.Id);
        await continuations.ReportAsync(deletion.Continuations, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Requeues, as <see cref="RequeueAsync"/> does, each job that has <paramref name="tag"/> when the call starts and is
    /// succeeded, dead-lettered or cancelled at its own step, for the dashboard's tags page.
    /// </summary>
    /// <remarks>
    /// A job in any other state, one that is gone and one whose unique key another active job holds are left unchanged
    /// and counted as skipped, the last also in <see cref="TaggedJobsBatch.SkippedKeyHeld"/>. See
    /// <see cref="ActOnTaggedJobsAsync"/> for which jobs one call takes and what a failure leaves.
    /// </remarks>
    /// <param name="tag">The tag.</param>
    /// <param name="after">The <see cref="TaggedJobsBatch.Next"/> of the call before; null to start at the first job with the tag.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentException"><paramref name="tag"/> is not a valid tag; nothing was changed.</exception>
    internal Task<TaggedJobsBatch> RequeueTaggedAsync(string tag, JobId? after, CancellationToken ct) =>
        ActOnTaggedJobsAsync("requeue", tag, after, async (store, id, token) =>
        {
            var requeue = await store.RequeueJobAsync(id, identity.Id, requiredState: null, token).ConfigureAwait(false);
            switch (requeue?.Outcome)
            {
                case JobRequeueOutcome.Requeued:
                    BellhopLog.JobRequeued(logger, requeue.Job.Id, requeue.Job.Name, requeue.PreviousState, identity.Id);
                    return TaggedJobStep.Change;
                case null or JobRequeueOutcome.StateRefused:
                    return TaggedJobStep.Skip;
                case JobRequeueOutcome.KeyHeld:
                    return TaggedJobStep.SkipKeyHeld;
                case { } unknown:
                    throw UnknownRequeueOutcome(store, unknown);
            }
        }, ct);

    /// <summary>
    /// Cancels, as <see cref="CancelAsync"/> does, each job that has <paramref name="tag"/> when the call starts: a job
    /// that has not started is cancelled, and a processing job has its cancellation recorded and its token signalled.
    /// </summary>
    /// <remarks>
    /// A job the store did not change, because it had finished, its cancellation was already requested or it is gone, is
    /// counted as skipped. See <see cref="ActOnTaggedJobsAsync"/> for which jobs one call takes and what a failure leaves.
    /// </remarks>
    /// <param name="tag">The tag.</param>
    /// <param name="after">The <see cref="TaggedJobsBatch.Next"/> of the call before; null to start at the first job with the tag.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentException"><paramref name="tag"/> is not a valid tag; nothing was changed.</exception>
    internal Task<TaggedJobsBatch> CancelTaggedAsync(string tag, JobId? after, CancellationToken ct) =>
        ActOnTaggedJobsAsync("cancel", tag, after, async (store, id, token) =>
        {
            var cancellation = await store.CancelJobAsync(id, identity.Id, token).ConfigureAwait(false);
            if (cancellation is not { Changed: true })
            {
                return TaggedJobStep.Skip;
            }

            await ReportCancellationAsync(cancellation, token).ConfigureAwait(false);
            return TaggedJobStep.Change;
        }, ct);

    /// <summary>
    /// Deletes, as <see cref="DeleteAsync"/> does, each job that has <paramref name="tag"/> when the call starts and is not
    /// processing at its own step, with its history, parameters, captured logs and tags, logging each removal.
    /// </summary>
    /// <remarks>
    /// A processing job and one that is gone are left unchanged and counted as skipped. See
    /// <see cref="ActOnTaggedJobsAsync"/> for which jobs one call takes and what a failure leaves.
    /// </remarks>
    /// <param name="tag">The tag.</param>
    /// <param name="after">The <see cref="TaggedJobsBatch.Next"/> of the call before; null to start at the first job with the tag.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentException"><paramref name="tag"/> is not a valid tag; nothing was changed.</exception>
    internal Task<TaggedJobsBatch> DeleteTaggedAsync(string tag, JobId? after, CancellationToken ct) =>
        ActOnTaggedJobsAsync("delete", tag, after, async (store, id, token) =>
        {
            var deletion = await store.DeleteJobAsync(id, identity.Id, token).ConfigureAwait(false);
            if (deletion is null || deletion.Job.State == JobState.Processing)
            {
                return TaggedJobStep.Skip;
            }

            await ReportDeletionAsync(deletion, token).ConfigureAwait(false);
            return TaggedJobStep.Change;
        }, ct);

    /// <summary>
    /// Runs one bulk action by tag: reads the jobs that have <paramref name="tag"/> after <paramref name="after"/> once,
    /// at most <see cref="JobIndexPage.MaxSize"/> of them, which is the action's snapshot, then gives each its own atomic
    /// store step through <paramref name="act"/>, in the index's order.
    /// </summary>
    /// <remarks>
    /// A job tagged after the read is neither touched nor counted. A refused job never fails the call. A failure or a
    /// cancellation midway leaves each job whole or untouched: those already changed stay changed and the rest are
    /// unchanged, it is logged with the counts so far and the job it came at, and it is thrown; running the action again
    /// is safe, as the jobs already changed are skipped.
    /// </remarks>
    private async Task<TaggedJobsBatch> ActOnTaggedJobsAsync(
        string action, string tag, JobId? after, Func<IJobStore, JobId, CancellationToken, Task<TaggedJobStep>> act, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tag);
        if (StoreText.FindProblem(tag, IJobIndex.MaxValueLength, allowBlank: true) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid, so nothing was changed. {problem}", nameof(tag));
        }

        var store = node.Get();
        var quotedTag = ConfigurationText.Quote(tag);
        int changed = 0, skipped = 0, keyHeld = 0;
        JobId? acting = null;
        IReadOnlyList<JobId> snapshot;
        try
        {
            snapshot = await store.QueryAsync(IJobIndex.TagIndex, tag, new JobIndexPage(JobIndexPage.MaxSize, after), ct).ConfigureAwait(false);
            foreach (var id in snapshot)
            {
                acting = id;
                var step = await act(store, id, ct).ConfigureAwait(false);
                if (step.Changed)
                {
                    changed++;
                }
                else
                {
                    skipped++;
                    keyHeld += step.KeyHeld ? 1 : 0;
                }
            }
        }
        catch (Exception exception) when (IsCallersCancellation(exception, ct))
        {
            BellhopLog.TaggedJobsActionStopped(logger, action, quotedTag, identity.Id, changed, skipped, keyHeld, acting?.Value ?? "none");
            throw;
        }
        catch (Exception exception)
        {
            BellhopLog.TaggedJobsActionFailed(logger, action, quotedTag, identity.Id, changed, skipped, keyHeld, acting?.Value ?? "none", exception);
            throw;
        }

        var next = snapshot.Count == JobIndexPage.MaxSize ? snapshot[^1] : null;
        BellhopLog.TaggedJobsActed(logger, identity.Id, action, quotedTag, snapshot.Count, changed, skipped, keyHeld, next?.Value ?? "none");
        return new TaggedJobsBatch(changed, skipped, keyHeld, next);
    }

    /// <summary>What one job's step of a bulk action by tag did: changed it, or skipped it, for a held unique key or not.</summary>
    private readonly record struct TaggedJobStep(bool Changed, bool KeyHeld)
    {
        public static TaggedJobStep Change => new(Changed: true, KeyHeld: false);

        public static TaggedJobStep Skip => new(Changed: false, KeyHeld: false);

        public static TaggedJobStep SkipKeyHeld => new(Changed: false, KeyHeld: true);
    }

    public async Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batchId);
        var store = node.Get();
        try
        {
            return await store.GetBatchAsync(batchId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.BatchReadFailed(logger, batchId, exception);
            throw;
        }
    }

    public async Task<BatchResult> CreateBatchAsync(
        string name, IReadOnlyList<BatchJob> jobs, IReadOnlyList<BatchContinuation>? continuations = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(jobs);
        if (NewJob.FindIdentifierProblem(name, BatchInfo.MaxNameLength) is { } problem)
        {
            throw new ArgumentException(
                $"The batch name is not valid, so nothing was stored. {problem} A batch name is 1 to {BatchInfo.MaxNameLength} " +
                "characters, with no control character and no white space at either end.",
                nameof(name));
        }

        if (jobs.Count == 0)
        {
            throw new ArgumentException("A batch has at least one job, so nothing was stored.", nameof(jobs));
        }

        for (var i = 0; i < jobs.Count; i++)
        {
            if (jobs[i] is null)
            {
                throw new ArgumentNullException(nameof(jobs), $"Job {i} of the batch is null, so nothing was stored.");
            }
        }

        continuations ??= [];
        for (var i = 0; i < continuations.Count; i++)
        {
            if (continuations[i] is not { } continuation)
            {
                throw new ArgumentNullException(nameof(continuations), $"Continuation {i} of the batch is null, so nothing was stored.");
            }

            if (!ContinuationRules.IsBatchCondition(continuation.Condition))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(continuations),
                    continuation.Condition,
                    $"The condition of continuation {i} is not {nameof(ContinuationCondition.OnBatchSucceeded)} or " +
                    $"{nameof(ContinuationCondition.OnBatchCompleted)}, so nothing was stored.");
            }
        }

        ct.ThrowIfCancellationRequested();

        // Read before any await, as for an enqueue: each member is the running job's child, and every job of the batch
        // carries its trace context, while a batch continuation continues the batch and has no parent.
        var execution = running.JobContext;
        var call = BeginCall(execution);
        const string transactionRefusal = "A batch cannot be created inside the application's database transaction in this version of Bellhop";
        var members = new List<PreparedJob>(jobs.Count);
        var batchContinuations = new List<PreparedJob>(continuations.Count);
        BatchResult result;
        BatchState state;
        try
        {
            // Every job is prepared before the store is asked, so a job that cannot be stored stores none.
            foreach (var job in jobs)
            {
                members.Add(await PrepareAsync(
                    job.Job, job.Job.GetType(), job.Options, at: null, delay: null, execution?.JobId, execution, call, TelemetryNames.Enqueue,
                    transactionRefusal, ct).ConfigureAwait(false));
            }

            foreach (var continuation in continuations)
            {
                batchContinuations.Add(await PrepareAsync(
                    continuation.Job, continuation.Job.GetType(), continuation.Options, at: null, delay: null, parentId: null, execution,
                    call, TelemetryNames.Enqueue, transactionRefusal, ct).ConfigureAwait(false));
            }

            var (store, first) = (members[0].Store, members[0].Request);
            var request = new NewBatch(
                name,
                members.ConvertAll(job => job.Request),
                batchContinuations.Select((job, i) => new NewBatchContinuation(job.Request, continuations[i].Condition)).ToList());
            var creation = await CallStoreAsync(
                async () => await store.CreateBatchAsync(request, identity.Id, ct).ConfigureAwait(false) ?? throw StoreBreach(
                    store, "returned no answer from CreateBatchAsync; it must return the batch it stored, or the entry it was refused at"),
                first.Name,
                first.Queue,
                ct,
                isRejection: static exception => exception is NotSupportedException)
                .ConfigureAwait(false);

            (result, state) = await ReadBatchAsync(members, batchContinuations, continuations, creation, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            members.ForEach(job => BellhopTracing.Failed(job.Producer, exception));
            batchContinuations.ForEach(job => BellhopTracing.Failed(job.Producer, exception));
            throw;
        }
        finally
        {
            members.ForEach(job => tracing.End(job.Producer));
            batchContinuations.ForEach(job => tracing.End(job.Producer));
        }

        var createdCount = result.Jobs.Count(job => !job.WasDuplicate);
        BellhopLog.BatchCreated(logger, result.BatchId, name, createdCount, jobs.Count, continuations.Count, state);

        // Every member created is stored enqueued; a batch continuation only when no member was created, so the batch
        // finished at once. One stored awaiting runs when the last member's outcome releases it.
        if (bellhop.RunsJobsInline)
        {
            var stored = StoredEnqueued(members, result.Jobs, static _ => true);
            stored.AddRange(StoredEnqueued(
                batchContinuations, result.Continuations, i => BatchRules.Release(state, continuations[i].Condition) is not null));
            await RunInlineAsync(members[0].Store, stored, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Reads the store's answer to a batch and reports each job it created. A job refused under
    /// <see cref="DuplicatePolicy.Error"/> ends the answer, and the call, with nothing stored.
    /// </summary>
    /// <returns>What the call returns, and the state the batch was stored in.</returns>
    private async Task<(BatchResult Result, BatchState State)> ReadBatchAsync(
        List<PreparedJob> members,
        List<PreparedJob> continuations,
        IReadOnlyList<BatchContinuation> given,
        BatchCreation creation,
        CancellationToken ct)
    {
        var store = members[0].Store;
        var (memberCreations, continuationCreations) = (creation.Members, creation.Continuations);

        // Members first, then continuations, as the store decides them.
        var prepared = members.Concat(continuations).ToList();
        var creations = memberCreations.Concat(continuationCreations).ToList();
        if (creations.Exists(created => created is null))
        {
            throw StoreBreach(store, "returned a creation list that holds no creation for a job");
        }

        var refusedAt = -1;
        for (var i = 0; i < creations.Count && i < prepared.Count; i++)
        {
            if (creations[i].Outcome == JobCreationOutcome.Duplicate && prepared[i].Request.DuplicatePolicy == DuplicatePolicy.Error)
            {
                refusedAt = i;
                break;
            }
        }

        var shapeKept = refusedAt >= 0
            ? creation.BatchId is null && creations.Count == refusedAt + 1 &&
              memberCreations.Count == Math.Min(refusedAt + 1, members.Count)
            : creation.BatchId is not null && memberCreations.Count == members.Count && continuationCreations.Count == continuations.Count;
        if (!shapeKept)
        {
            throw StoreBreach(
                store,
                $"answered a batch of {members.Count} jobs and {continuations.Count} continuations with batch id " +
                $"{creation.BatchId ?? "none"}, {memberCreations.Count} member creations and {continuationCreations.Count} " +
                "continuation creations; it must store the batch and return one creation for each job, or store nothing and end at " +
                $"the job refused under {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.Error)}");
        }

        if (refusedAt >= 0)
        {
            prepared[refusedAt].Producer?.SetTag(TelemetryNames.MessageId, creations[refusedAt].JobId.Value);

            // Throws DuplicateJobException, after the check that the job has a unique key at all.
            ResolveDuplicate(prepared[refusedAt], creations[refusedAt], hasTime: false);
        }

        var results = new List<EnqueueResult>(prepared.Count);
        for (var i = 0; i < prepared.Count; i++)
        {
            var (job, created) = (prepared[i], creations[i]);
            job.Producer?.SetTag(TelemetryNames.MessageId, created.JobId.Value);
            results.Add(ResolveDuplicate(job, created, hasTime: false) ?? new EnqueueResult(created.JobId, WasDuplicate: false));
        }

        var memberResults = results.Take(members.Count).ToList();
        var state = BatchRules.StateAtCreation(memberResults.Count(job => !job.WasDuplicate));
        if (creation.State != state)
        {
            throw StoreBreach(
                store,
                $"reported batch {creation.BatchId} as stored {creation.State?.ToString() ?? "in no state"} with " +
                $"{memberResults.Count(job => !job.WasDuplicate)} members created; it must store it {state}");
        }

        for (var i = 0; i < prepared.Count; i++)
        {
            if (results[i].WasDuplicate)
            {
                continue;
            }

            var expected = i < members.Count || BatchRules.Release(state, given[i - members.Count].Condition) is not null
                ? JobState.Enqueued
                : JobState.Awaiting;
            if (creations[i].State != expected)
            {
                throw StoreBreach(
                    store,
                    $"reported {(i < members.Count ? "member" : "continuation")} job {creations[i].JobId} of batch {creation.BatchId} as " +
                    $"stored {creations[i].State?.ToString() ?? "in no state"}; it must store it {expected}");
            }
        }

        // Only once the whole answer is known to keep the contract, so no event names a job the store did not keep.
        for (var i = 0; i < prepared.Count; i++)
        {
            if (!results[i].WasDuplicate)
            {
                await CreatedAsync(prepared[i], results[i].JobId, inApplicationTransaction: false, ct).ConfigureAwait(false);
            }
        }

        return (new BatchResult(creation.BatchId!, memberResults, results.Skip(members.Count).ToList()), state);
    }

    private async Task<EnqueueResult> CreateAsync(
        object job,
        Type declaredType,
        EnqueueOptions? options,
        DateTimeOffset? at,
        TimeSpan? delay,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ct.ThrowIfCancellationRequested();

        // Read in the caller's flow, before any await: a job created during an execution is that execution's child.
        var parent = running.JobContext;
        var call = BeginCall(parent) with { Parameters = parameters };

        var isEnqueue = at is null && delay is null;
        var operation = isEnqueue ? TelemetryNames.Enqueue : TelemetryNames.Schedule;

        // Inline execution runs the job inside this call, before the application's transaction commits, when the job is
        // not visible yet; a schedule call only stores it.
        var transactionRefusal = bellhop.RunsJobsInline && isEnqueue
            ? "Under inline execution an enqueue runs its job inside the call, before the application's database transaction " +
              "commits and while the job is not visible yet, so a job cannot be enqueued inside that transaction"
            : null;
        var prepared = await PrepareAsync(job, declaredType, options, at, delay, parent?.JobId, parent, call, operation, transactionRefusal, ct)
            .ConfigureAwait(false);
        var (store, request) = (prepared.Store, prepared.Request);
        var transaction = options?.Transaction;
        JobId created;
        try
        {
            var creation = await CallStoreAsync(
                async () => await (transaction is null
                    ? store.CreateJobAsync(request, identity.Id, ct)
                    : store.CreateJobInTransactionAsync(request, transaction, identity.Id, ct)).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no id from " +
                    $"{(transaction is null ? nameof(IJobStore.CreateJobAsync) : nameof(IJobStore.CreateJobInTransactionAsync))}; it must " +
                    "return the new job's id, or the id of the active job that holds its unique key."),
                request.Name,
                request.Queue,
                ct,
                // In the application's transaction, an ArgumentException is the store refusing the transaction itself.
                isRejection: exception => exception is NotSupportedException ||
                    (transaction is not null ? exception is ArgumentException : delay is not null && exception is ArgumentOutOfRangeException))
                .ConfigureAwait(false);

            prepared.Producer?.SetTag(TelemetryNames.MessageId, creation.JobId.Value);
            if (ResolveDuplicate(prepared, creation, hasTime: !isEnqueue) is { } duplicate)
            {
                return duplicate;
            }

            created = creation.JobId;
            await CreatedAsync(prepared, created, inApplicationTransaction: transaction is not null, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            BellhopTracing.Failed(prepared.Producer, exception);
            throw;
        }
        finally
        {
            tracing.End(prepared.Producer);
        }

        // Only an enqueue: a schedule call stores the job without running it, whatever its time.
        if (bellhop.RunsJobsInline && isEnqueue)
        {
            await RunInlineAsync(store, [InlineWork.Of(created, request)], ct).ConfigureAwait(false);
        }

        return new EnqueueResult(created, WasDuplicate: false);
    }

    public async Task<IReadOnlyList<EnqueueResult>> EnqueueManyAsync<TJob>(
        IEnumerable<TJob> jobs, Func<TJob, EnqueueOptions?>? options = null, CancellationToken ct = default)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ct.ThrowIfCancellationRequested();

        // Read before any await, as for an enqueue: every job created during an execution is that execution's child.
        var execution = running.JobContext;
        var call = BeginCall(execution);
        var prepared = jobs.TryGetNonEnumeratedCount(out var known) ? new List<PreparedJob>(known) : [];
        List<EnqueueResult> results;
        try
        {
            // Every job is prepared before the store is asked, so a job that cannot be stored stores none.
            foreach (var job in jobs)
            {
                var index = prepared.Count;
                if (job is null)
                {
                    throw new ArgumentException($"The job at index {index} is null, so nothing was stored.", nameof(jobs));
                }

                prepared.Add(await PrepareAsync(
                    job, typeof(TJob), options?.Invoke(job), at: null, delay: null, execution?.JobId, execution, call, TelemetryNames.Enqueue,
                    transactionRefusal: "A bulk enqueue cannot be made inside the application's database transaction in this version of Bellhop",
                    ct)
                    .ConfigureAwait(false));
            }

            if (prepared.Count == 0)
            {
                // Even a call with nothing to store needs a running node.
                _ = node.Get();
                return [];
            }

            var store = prepared[0].Store;
            var requests = prepared.ConvertAll(job => job.Request);

            // The store's own rule, checked here too, so the caller's mistake is thrown before the store is reached.
            NewJob.RequireBulkEnqueue(requests, nameof(jobs));
            IReadOnlyList<JobCreation> creations;
            try
            {
                creations = await CallStoreAsync(
                    async () => OnePerJob(store, await store.CreateJobsAsync(requests, identity.Id, ct).ConfigureAwait(false), requests.Count),
                    exception => BellhopLog.JobsCreationFailed(logger, requests.Count, exception),
                    ct,
                    isRejection: static exception => exception is NotSupportedException or DuplicateJobException)
                    .ConfigureAwait(false);
            }
            catch (DuplicateJobException exception) when (exception is { JobName: { } name, ExistingJobId: { } holder })
            {
                BellhopLog.DuplicateJobRejected(logger, name, holder);
                throw;
            }

            results = await ReadBulkAsync(prepared, creations, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            prepared.ForEach(job => BellhopTracing.Failed(job.Producer, exception));
            throw;
        }
        finally
        {
            prepared.ForEach(job => tracing.End(job.Producer));
        }

        // A bulk enqueue stores every job it creates enqueued.
        if (bellhop.RunsJobsInline)
        {
            await RunInlineAsync(prepared[0].Store, StoredEnqueued(prepared, results, static _ => true), ct).ConfigureAwait(false);
        }

        return results;
    }

    /// <exception cref="InvalidOperationException">The store did not return one creation per job.</exception>
    private static IReadOnlyList<JobCreation> OnePerJob(IJobStore store, IReadOnlyList<JobCreation>? creations, int count)
    {
        var nullAt = -1;
        for (var i = 0; creations is not null && i < creations.Count; i++)
        {
            if (creations[i] is null)
            {
                nullAt = i;
                break;
            }
        }

        if (creations is not null && creations.Count == count && nullAt < 0)
        {
            return creations;
        }

        var answer = creations is null ? "no" : creations.Count.ToString(CultureInfo.InvariantCulture);
        var nullResult = nullAt >= 0 ? $", result {nullAt} null" : "";
        throw new InvalidOperationException(
            $"The store {store.GetType().FullName} returned {answer} results from CreateJobsAsync for {count} jobs{nullResult}; " +
            "it must return one per job, in the call's order.");
    }

    /// <summary>
    /// Reads the store's answer to a bulk enqueue and reports each job it created, once the whole answer is known to keep
    /// the contract, so no event names a job the store did not keep.
    /// </summary>
    private async Task<List<EnqueueResult>> ReadBulkAsync(List<PreparedJob> prepared, IReadOnlyList<JobCreation> creations, CancellationToken ct)
    {
        var results = new List<EnqueueResult>(prepared.Count);
        for (var i = 0; i < prepared.Count; i++)
        {
            var (job, creation) = (prepared[i], creations[i]);
            job.Producer?.SetTag(TelemetryNames.MessageId, creation.JobId.Value);

            // The store refuses an Error call as a whole, by throwing; a duplicate answered for one means it stored the rest.
            if (creation.Outcome == JobCreationOutcome.Duplicate && job.Request is { UniqueKey: not null, DuplicatePolicy: DuplicatePolicy.Error })
            {
                throw new InvalidOperationException(
                    $"The store {job.Store.GetType().FullName} reported job {creation.JobId} as holding the unique key of a job " +
                    $"under {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.Error)} in CreateJobsAsync; it must store none " +
                    $"of the call's jobs and throw {nameof(DuplicateJobException)}.");
            }

            results.Add(ResolveDuplicate(job, creation, hasTime: false) ?? new EnqueueResult(creation.JobId, WasDuplicate: false));
        }

        for (var i = 0; i < prepared.Count; i++)
        {
            if (!results[i].WasDuplicate)
            {
                await CreatedAsync(prepared[i], results[i].JobId, inApplicationTransaction: false, ct).ConfigureAwait(false);
            }
        }

        return results;
    }

    public async Task<EnqueueResult> ContinueWithAsync<TJob>(
        JobId parentId, TJob job, ContinuationCondition condition, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(parentId);
        ArgumentNullException.ThrowIfNull(job);

        if (!ContinuationRules.IsJobCondition(condition))
        {
            throw new ArgumentOutOfRangeException(
                nameof(condition),
                condition,
                $"The condition is not {nameof(ContinuationCondition.OnSuccess)}, {nameof(ContinuationCondition.OnFailure)} or " +
                $"{nameof(ContinuationCondition.OnCompletion)}, so nothing was stored.");
        }

        ct.ThrowIfCancellationRequested();

        // Read before any await, as for an enqueue: the continuation carries the running job's trace context, while its
        // parent is the job it continues.
        var execution = running.JobContext;

        // The store gives the continuation its parent's correlation id in the same step as it stores it; read here too so
        // the middleware sees the id the job is stored with, and no source is consulted for a parent that has one.
        var parentStore = node.Get();
        var parent = await ReadAsync(() => parentStore.GetJobAsync(parentId, ct), parentId, ct).ConfigureAwait(false)
            ?? throw new ParentJobNotFoundException(parentId);
        var call = BeginCall(execution, parent.CorrelationId);
        var prepared = await PrepareAsync(
            job, typeof(TJob), options, at: null, delay: null, parentId, execution, call, TelemetryNames.Enqueue,
            transactionRefusal: "A continuation cannot be created inside the application's database transaction in this version of Bellhop", ct)
            .ConfigureAwait(false);
        var (store, request) = (prepared.Store, prepared.Request);
        JobId id;
        JobState state;
        try
        {
            var creation = await CallStoreAsync(
                () => store.CreateContinuationAsync(request, condition, identity.Id, ct),
                request.Name,
                request.Queue,
                ct,
                isRejection: static exception => exception is NotSupportedException)
                .ConfigureAwait(false)
                ?? throw new ParentJobNotFoundException(parentId);

            prepared.Producer?.SetTag(TelemetryNames.MessageId, creation.JobId.Value);
            if (ResolveDuplicate(prepared, creation, hasTime: false) is { } duplicate)
            {
                return duplicate;
            }

            state = creation.State is { } stored and (JobState.Enqueued or JobState.Awaiting or JobState.Cancelled)
                ? stored
                : throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} reported continuation {creation.JobId} as stored " +
                    $"{creation.State?.ToString() ?? "in no state"}; it must report the state it stored it in: " +
                    $"{nameof(JobState.Enqueued)}, {nameof(JobState.Awaiting)} or {nameof(JobState.Cancelled)}.");
            id = creation.JobId;
            await CreatedAsync(prepared, id, inApplicationTransaction: false, ct).ConfigureAwait(false);
            BellhopLog.ContinuationAdded(logger, id, request.Name, parentId, condition, state);
            if (state == JobState.Cancelled)
            {
                await continuations.CancelledAsync(id, request.Name, request.Queue, attempt: 0, parentId, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            BellhopTracing.Failed(prepared.Producer, exception);
            throw;
        }
        finally
        {
            tracing.End(prepared.Producer);
        }

        // Stored enqueued when its parent had already finished with an outcome that releases it; an awaiting one runs
        // when its parent's outcome releases it.
        if (bellhop.RunsJobsInline && state == JobState.Enqueued)
        {
            await RunInlineAsync(store, [InlineWork.Of(id, request)], ct).ConfigureAwait(false);
        }

        return new EnqueueResult(id, WasDuplicate: false);
    }

    public async Task<IReadOnlyList<EnqueueResult>> ChainAsync(IReadOnlyList<ChainStep> steps, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0)
        {
            throw new ArgumentException("A chain has at least one step, so nothing was stored.", nameof(steps));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is null)
            {
                throw new ArgumentNullException(nameof(steps), $"Step {i} of the chain is null, so nothing was stored.");
            }
        }

        ct.ThrowIfCancellationRequested();

        // Read before any await, as for an enqueue: the first step is the running job's child, and the store makes each
        // later step the child of the one before it.
        var execution = running.JobContext;
        var call = BeginCall(execution);
        var prepared = new List<PreparedJob>(steps.Count);
        List<EnqueueResult> results;
        List<JobState?> stored;
        try
        {
            // Every step is prepared before the store is asked, so a step that cannot be stored stores none.
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                prepared.Add(await PrepareAsync(
                    step.Job, step.Job.GetType(), step.Options, at: null, delay: null, i == 0 ? execution?.JobId : null, execution,
                    call, TelemetryNames.Enqueue,
                    transactionRefusal: "A chain cannot be created inside the application's database transaction in this version of Bellhop",
                    ct).ConfigureAwait(false));
            }

            var (store, first) = (prepared[0].Store, prepared[0].Request);
            var requests = prepared.ConvertAll(job => job.Request);
            var creations = await CallStoreAsync(
                async () => await store.CreateChainAsync(requests, identity.Id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no list from CreateChainAsync; it must return one creation for " +
                    "each step it decided."),
                first.Name,
                first.Queue,
                ct,
                isRejection: static exception => exception is NotSupportedException)
                .ConfigureAwait(false);

            (results, stored) = await ReadChainAsync(prepared, creations, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            prepared.ForEach(job => BellhopTracing.Failed(job.Producer, exception));
            throw;
        }
        finally
        {
            prepared.ForEach(job => tracing.End(job.Producer));
        }

        var createdCount = results.Count(result => !result.WasDuplicate);
        BellhopLog.ChainCreated(logger, steps.Count, createdCount, results[0].JobId);

        // The first step, and a later one after a duplicate whose holder had already finished; an awaiting step runs when
        // the step before it releases it.
        if (bellhop.RunsJobsInline)
        {
            await RunInlineAsync(prepared[0].Store, StoredEnqueued(prepared, results, i => stored[i] == JobState.Enqueued), ct)
                .ConfigureAwait(false);
        }

        return results;
    }

    /// <summary>
    /// Reads the store's answer to a chain, step by step, and reports each step it created. A step refused under
    /// <see cref="DuplicatePolicy.Error"/> ends the answer, and the call, with nothing stored.
    /// </summary>
    /// <returns>What the call returns, and the state each step was stored in; null for a duplicate.</returns>
    private async Task<(List<EnqueueResult> Results, List<JobState?> States)> ReadChainAsync(
        List<PreparedJob> prepared, IReadOnlyList<JobCreation> creations, CancellationToken ct)
    {
        var store = prepared[0].Store;
        var refusedAt = -1;
        for (var i = 0; i < creations.Count && i < prepared.Count; i++)
        {
            if (creations[i] is not { } creation)
            {
                throw StoreBreach(store, $"returned no creation for step {i}");
            }

            if (creation.Outcome == JobCreationOutcome.Duplicate && prepared[i].Request.DuplicatePolicy == DuplicatePolicy.Error)
            {
                refusedAt = i;
                break;
            }
        }

        if (refusedAt >= 0 ? refusedAt != creations.Count - 1 : creations.Count != prepared.Count)
        {
            throw StoreBreach(
                store,
                $"returned {creations.Count} creations for a chain of {prepared.Count} steps; it must return one for each step, or " +
                $"end at a step refused under {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.Error)}");
        }

        if (refusedAt >= 0)
        {
            prepared[refusedAt].Producer?.SetTag(TelemetryNames.MessageId, creations[refusedAt].JobId.Value);

            // Throws DuplicateJobException, after the check that the step has a unique key at all.
            ResolveDuplicate(prepared[refusedAt], creations[refusedAt], hasTime: false);
        }

        var results = new List<EnqueueResult>(prepared.Count);
        for (var i = 0; i < prepared.Count; i++)
        {
            var (job, creation) = (prepared[i], creations[i]);
            job.Producer?.SetTag(TelemetryNames.MessageId, creation.JobId.Value);
            if (ResolveDuplicate(job, creation, hasTime: false) is { } duplicate)
            {
                results.Add(duplicate);
                continue;
            }

            if (creation.State is not (JobState.Enqueued or JobState.Awaiting))
            {
                throw StoreBreach(
                    store,
                    $"reported step {i}, job {creation.JobId}, as stored {creation.State?.ToString() ?? "in no state"}; it must " +
                    $"report the state it stored the step in: {nameof(JobState.Enqueued)} or {nameof(JobState.Awaiting)}");
            }

            results.Add(new EnqueueResult(creation.JobId, WasDuplicate: false));
        }

        // Only once the whole answer is known to keep the contract, so no event names a job the store did not keep.
        for (var i = 0; i < prepared.Count; i++)
        {
            if (!results[i].WasDuplicate)
            {
                await CreatedAsync(prepared[i], results[i].JobId, inApplicationTransaction: false, ct).ConfigureAwait(false);
            }
        }

        return (results, creations.Select(creation => creation.State).ToList());
    }

    /// <summary>
    /// Runs the jobs a creating call stored enqueued in the call, under Inline execution. Resolved here, as only Inline
    /// execution needs the runner.
    /// </summary>
    private Task RunInlineAsync(IJobStore store, IReadOnlyList<InlineWork> jobs, CancellationToken ct) =>
        services.GetRequiredService<InlineRunner>().RunCreatedAsync(store, jobs, ct);

    /// <summary>The jobs of a creating call that it created, rather than found as duplicates, and stored enqueued, in its order.</summary>
    private static List<InlineWork> StoredEnqueued(List<PreparedJob> prepared, IReadOnlyList<EnqueueResult> results, Func<int, bool> isEnqueued)
    {
        var stored = new List<InlineWork>();
        for (var i = 0; i < results.Count; i++)
        {
            if (!results[i].WasDuplicate && isEnqueued(i))
            {
                stored.Add(InlineWork.Of(results[i].JobId, prepared[i].Request));
            }
        }

        return stored;
    }

    private static InvalidOperationException StoreBreach(IJobStore store, string what) =>
        new($"The store {store.GetType().FullName} {what}.");

    /// <summary>
    /// Everything a creating call does for one job before the store is asked to keep it: finds its registration, resolves
    /// its settings and tags, writes its payload within the limits, runs the enqueue middleware, and starts its producer
    /// span, which the caller ends. The job is stored with <paramref name="parentId"/>, the running job's, the job a
    /// continuation continues, or none, with the correlation id of <paramref name="call"/>, and carries the trace context
    /// of <paramref name="execution"/>, the running job's context read in the caller's flow. A transaction in
    /// <paramref name="options"/> is refused on a store without transactional enqueue, and with
    /// <paramref name="transactionRefusal"/>, why this call cannot take one, when it is set.
    /// </summary>
    private async Task<PreparedJob> PrepareAsync(
        object job,
        Type declaredType,
        EnqueueOptions? options,
        DateTimeOffset? at,
        TimeSpan? delay,
        JobId? parentId,
        JobContext? execution,
        CreatingCall call,
        string operation,
        string? transactionRefusal,
        CancellationToken ct)
    {
        var registration = FindRegistration(job.GetType(), declaredType);
        var metadata = jobs.GetMetadata(registration);
        var tags = ResolveTags(options, metadata);
        var queue = ResolveQueue(options, metadata, registration.Name);
        var limits = bellhopOptions.Value;
        var (maxAttempts, retryDelays) = ResolveRetries(options, metadata, limits);
        var timeout = ResolveTimeout(options, metadata, limits);
        var (uniqueKey, duplicatePolicy) = ResolveUniqueness(options, metadata);
        var store = node.Get();
        string payload;
        try
        {
            payload = payloads.Write(registration, job);
        }
        catch (JobPayloadException exception)
        {
            BellhopLog.JobCreationFailed(logger, registration.Name, queue, exception);
            throw;
        }

        var size = (long)Encoding.UTF8.GetByteCount(payload);
        if (size > limits.PayloadHardLimit)
        {
            throw new JobPayloadTooLargeException(registration.Name, size, limits.PayloadHardLimit);
        }

        var (concurrencyKey, rateLimitKey, isLongRunning) = ResolveThrottles(options, metadata, payload, registration.Name);
        var parameters = call.Parameters;
        if (call.Middleware.Count > 0)
        {
            (tags, parameters) = await StampAsync(job, registration, queue, parentId, call, tags, ct).ConfigureAwait(false);
        }

        var producer = tracing.StartSend(operation, registration.Name, queue, execution);
        try
        {
            if (options?.Transaction is not null)
            {
                var capabilities = await CallStoreAsync(() => store.GetCapabilitiesAsync(ct), registration.Name, queue, ct).ConfigureAwait(false);
                RejectTransaction(store, capabilities, transactionRefusal);
            }

            var (traceParent, traceState) = BellhopTracing.ContextToStore(producer, execution);
            var request = new NewJob(
                registration.Name,
                payload,
                queue,
                options?.Priority ?? metadata.Priority ?? 0,
                at,
                delay,
                parentId,
                traceParent,
                traceState,
                maxAttempts,
                retryDelays,
                timeout,
                uniqueKey,
                duplicatePolicy,
                concurrencyKey,
                rateLimitKey,
                isLongRunning,
                tags,
                call.CorrelationId,
                parameters);
            return new PreparedJob(store, request, size, producer);
        }
        catch (Exception exception)
        {
            BellhopTracing.Failed(producer, exception);
            tracing.End(producer);
            throw;
        }
    }

    /// <summary>
    /// What a creation the store did not make means for the call: the existing job's id as a duplicate, or the
    /// <see cref="DuplicateJobException"/> the Error policy asks for; null when the store created the job. Without a time
    /// or a delay (<paramref name="hasTime"/>), the store cannot have rescheduled.
    /// </summary>
    /// <exception cref="InvalidOperationException">The answer breaks the store's contract.</exception>
    private EnqueueResult? ResolveDuplicate(PreparedJob prepared, JobCreation creation, bool hasTime)
    {
        var (store, request, id) = (prepared.Store, prepared.Request, creation.JobId);
        if (creation.Outcome == JobCreationOutcome.Created)
        {
            return null;
        }

        if (request.UniqueKey is not { } uniqueKey)
        {
            throw new InvalidOperationException(
                $"The store {store.GetType().FullName} reported job {id} as holding the unique key of a job that has none; " +
                "it must store a job without a unique key.");
        }

        switch (creation.Outcome)
        {
            case JobCreationOutcome.Rescheduled when request.DuplicatePolicy != DuplicatePolicy.ReplaceSchedule || !hasTime:
                throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} reported job {id} as rescheduled for a call that cannot move a job's time; " +
                    $"it must reschedule only for a call with a time or a delay under {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.ReplaceSchedule)}.");
            case JobCreationOutcome.Duplicate when request.DuplicatePolicy == DuplicatePolicy.Error:
                BellhopLog.DuplicateJobRejected(logger, request.Name, id);
                throw new DuplicateJobException(request.Name, uniqueKey, id);
            case JobCreationOutcome.Duplicate:
                BellhopLog.DuplicateJobIgnored(logger, request.Name, id, request.DuplicatePolicy);
                return new EnqueueResult(id, WasDuplicate: true);
            case JobCreationOutcome.Rescheduled:
                BellhopLog.DuplicateJobRescheduled(logger, request.Name, id);
                return new EnqueueResult(id, WasDuplicate: true);
            default:
                return null;
        }
    }

    /// <summary>
    /// What every job the store created is reported with: the soft limit's warning, the metric and OnEnqueued. A job
    /// created in the application's transaction gets only the warning and a log entry of its own: Bellhop cannot see that
    /// transaction commit, and a job it rolls back must be neither counted nor announced.
    /// </summary>
    private async Task CreatedAsync(PreparedJob prepared, JobId id, bool inApplicationTransaction, CancellationToken ct)
    {
        var (request, limits) = (prepared.Request, bellhopOptions.Value);
        if (prepared.PayloadSize > limits.PayloadSoftLimit)
        {
            BellhopLog.PayloadAboveSoftLimit(logger, id, request.Name, prepared.PayloadSize, limits.PayloadSoftLimit);
        }

        if (inApplicationTransaction)
        {
            BellhopLog.JobCreatedInTransaction(logger, id, request.Name, request.Queue);
            return;
        }

        metrics.Enqueued(request.Name, request.Queue);
        await events.EnqueuedAsync(
            new JobEvent { JobId = id, JobName = request.Name, Queue = request.Queue, Attempt = 0, Node = identity.Id }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The job's own registration, or else that of a registered type it derives from that declares it with
    /// [JsonDerivedType]. A base that does not declare it would store only the base's data, so it is not used.
    /// </summary>
    private JobRegistration FindRegistration(Type jobType, Type declaredType)
    {
        if (jobs.TryGet(jobType, out var registration))
        {
            return registration;
        }

        var candidates = declaredType == jobType ? BaseTypes(jobType) : BaseTypes(jobType).Prepend(declaredType);
        JobRegistration? undeclaring = null;
        foreach (var candidate in candidates)
        {
            if (!jobs.TryGet(candidate, out var baseRegistration))
            {
                continue;
            }

            if (DeclaresDerivedType(candidate, jobType))
            {
                return baseRegistration;
            }

            undeclaring ??= baseRegistration;
        }

        var reason = undeclaring is null
            ? "is not registered"
            : $"is not registered, and the registered type {undeclaring.JobType.FullName} it derives from does not declare it " +
              $"with [JsonDerivedType(typeof({jobType.Name}), ...)], so only that type's data would be stored";
        throw new InvalidOperationException(
            $"The job type {jobType.FullName} {reason}, so it cannot be enqueued. Register it with " +
            $"AddJob<{jobType.Name}, THandler>() or AddJobsFromAssemblyContaining<T>() in AddBellhop.");
    }

    private static IEnumerable<Type> BaseTypes(Type type)
    {
        for (var current = type.BaseType; current is not null && current != typeof(object); current = current.BaseType)
        {
            yield return current;
        }
    }

    private static bool DeclaresDerivedType(Type baseType, Type derivedType) =>
        baseType.GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: false).Any(a => a.DerivedType == derivedType);

    private static bool IsCallersCancellation(Exception exception, CancellationToken ct) =>
        exception is OperationCanceledException && ct.IsCancellationRequested;

    private static InvalidOperationException UnknownRequeueOutcome(IJobStore store, JobRequeueOutcome outcome) =>
        new($"The store {store.GetType().FullName} answered a requeue with the outcome {outcome}, which is not one of " +
            $"{nameof(JobRequeueOutcome)}'s; it must answer with a defined value.");

    // isRejection picks out what the store's contract documents as rejecting the call before anything is stored: the
    // caller's mistake, thrown without the log entry that says the job may have been stored.
    private Task<T> CallStoreAsync<T>(
        Func<Task<T>> call, string jobName, string queue, CancellationToken ct, Func<Exception, bool>? isRejection = null) =>
        CallStoreAsync(call, exception => BellhopLog.JobCreationFailed(logger, jobName, queue, exception), ct, isRejection);

    private static async Task<T> CallStoreAsync<T>(
        Func<Task<T>> call, Action<Exception> logFailure, CancellationToken ct, Func<Exception, bool>? isRejection = null)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct) && isRejection?.Invoke(exception) != true)
        {
            logFailure(exception);
            throw;
        }
    }

    private static void RejectTransaction(IJobStore store, StoreCapabilities capabilities, string? refusal)
    {
        if (!capabilities.HasFlag(StoreCapabilities.TransactionalEnqueue))
        {
            throw new NotSupportedException(
                $"The store {store.GetType().FullName} does not support transactional enqueue " +
                $"({nameof(StoreCapabilities)}.{nameof(StoreCapabilities.TransactionalEnqueue)}), so a job cannot be created " +
                $"inside a database transaction on it, and nothing was stored. Leave {nameof(EnqueueOptions)}." +
                $"{nameof(EnqueueOptions.Transaction)} unset, or use a store whose capabilities include it.");
        }

        if (refusal is not null)
        {
            throw new NotSupportedException(
                $"{refusal}, so nothing was stored. Leave {nameof(EnqueueOptions)}.{nameof(EnqueueOptions.Transaction)} unset.");
        }
    }

    /// <summary>Per enqueue, then the job type's, then the default queue; the job is stored in what wins.</summary>
    /// <exception cref="ArgumentException">The queue that wins is not a valid queue name.</exception>
    internal static string ResolveQueue(EnqueueOptions? options, JobMetadata metadata, string jobName)
    {
        var queue = options?.Queue ?? metadata.Queue ?? BellhopWorkerOptions.DefaultQueue;
        if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
        {
            var source = options?.Queue is null
                ? $"The queue configured for job \"{jobName}\""
                : $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.Queue)}";
            throw new ArgumentException(
                $"{source} is not a valid queue name, so nothing was stored. {problem} A queue name is 1 to " +
                $"{NewJob.MaxQueueLength} characters, with no control character and no white space at either end.",
                nameof(options));
        }

        return queue;
    }

    /// <summary>Per enqueue, then the job type's, then the global settings; the job is stored with what wins.</summary>
    internal static (int MaxAttempts, IReadOnlyList<TimeSpan> RetryDelays) ResolveRetries(
        EnqueueOptions? options, JobMetadata metadata, BellhopOptions global)
    {
        if (options?.MaxAttempts is < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxAttempts,
                $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.MaxAttempts)} is {options.MaxAttempts}, so nothing was stored; it must be at least 1.");
        }

        if (options?.RetryDelays is { } given && RetryBackoff.FindProblem(given) is { } problem)
        {
            throw new ArgumentException(
                $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.RetryDelays)} is not valid, so nothing was stored. {problem}",
                nameof(options));
        }

        return (
            options?.MaxAttempts ?? metadata.MaxAttempts ?? global.MaxAttempts,
            options?.RetryDelays ?? metadata.RetryDelays ?? global.RetryDelays ?? RetryBackoff.DefaultDelays);
    }

    /// <summary>Per enqueue, then the job type's, then the global DefaultJobTimeout; the job is stored with what wins.</summary>
    internal static TimeSpan ResolveTimeout(EnqueueOptions? options, JobMetadata metadata, BellhopOptions global)
    {
        if (options?.Timeout is { } given && JobTimeout.FindProblem(given) is { } problem)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                given,
                $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.Timeout)} is not valid, so nothing was stored. {problem}");
        }

        return options?.Timeout ?? metadata.Timeout ?? global.DefaultJobTimeout;
    }

    /// <summary>
    /// The call's unique key, and the policy for it: per enqueue, then the job type's, then Ignore. The key comes only
    /// from the call, since it depends on the job's data; the policy applies only when there is one.
    /// </summary>
    private static (string? UniqueKey, DuplicatePolicy Policy) ResolveUniqueness(EnqueueOptions? options, JobMetadata metadata)
    {
        if (options?.UniqueKey is { } key && NewJob.FindIdentifierProblem(key, NewJob.MaxUniqueKeyLength) is { } problem)
        {
            throw new ArgumentException(
                $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.UniqueKey)} is not a valid unique key, so nothing was stored. " +
                $"{problem} A unique key is 1 to {NewJob.MaxUniqueKeyLength} characters, with no control character and no " +
                "white space at either end.",
                nameof(options));
        }

        if (options?.DuplicatePolicy is { } given && !Enum.IsDefined(given))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                given,
                $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.DuplicatePolicy)} is not a defined value, so nothing was stored.");
        }

        return (options?.UniqueKey, options?.DuplicatePolicy ?? metadata.DuplicatePolicy ?? DuplicatePolicy.Ignore);
    }

    /// <summary>
    /// The job's throttles: its concurrency key per enqueue, then the job type's, with each placeholder filled from the
    /// serialized job; the job type's rate-limit key and LongRunning flag.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A key is not valid, the concurrency key is not a valid key template, or a placeholder cannot be filled from the job.
    /// </exception>
    internal static (string? ConcurrencyKey, string? RateLimitKey, bool IsLongRunning) ResolveThrottles(
        EnqueueOptions? options, JobMetadata metadata, string payload, string jobName)
    {
        string? concurrencyKey = null;
        if ((options?.ConcurrencyKey ?? metadata.ConcurrencyKey) is { } template)
        {
            var source = options?.ConcurrencyKey is null
                ? $"The concurrency key configured for job \"{jobName}\""
                : $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.ConcurrencyKey)}";
            if (ConcurrencyKeyTemplate.FindProblem(template) is { } syntaxProblem)
            {
                throw new ArgumentException(
                    $"{source} is not a valid key template, so nothing was stored. {syntaxProblem} A placeholder is a property " +
                    "name in braces, such as {TenantId}, and a key holds no other brace.",
                    nameof(options));
            }

            concurrencyKey = template;
            if (ConcurrencyKeyTemplate.HasPlaceholder(template))
            {
                if (ConcurrencyKeyTemplate.TryFill(template, payload, out var filled) is { } fillProblem)
                {
                    throw new ArgumentException($"{source} could not be filled from the job, so nothing was stored. {fillProblem}", nameof(options));
                }

                concurrencyKey = filled;
                source += " as filled from the job";
            }

            RequireThrottleKey(concurrencyKey, source, "concurrency", nameof(options));
        }

        if (metadata.RateLimitKey is { } rateLimitKey)
        {
            RequireThrottleKey(rateLimitKey, $"The rate-limit key configured for job \"{jobName}\"", "rate-limit", nameof(options));
        }

        return (concurrencyKey, metadata.RateLimitKey, metadata.LongRunning ?? false);
    }

    private static void RequireThrottleKey(string key, string source, string kind, string paramName)
    {
        if (NewJob.FindIdentifierProblem(key, NewJob.MaxThrottleKeyLength) is { } problem)
        {
            throw new ArgumentException(
                $"{source} is not a valid {kind} key, so nothing was stored. {problem} A {kind} key is 1 to " +
                $"{NewJob.MaxThrottleKeyLength} characters, with no control character and no white space at either end.",
                paramName);
        }
    }

    /// <summary>
    /// What every job of one creating call shares, read before its first job is prepared: its correlation id, the
    /// running job's or else one captured in the caller's flow before any producer span is current, and the enqueue
    /// middleware registered then.
    /// </summary>
    /// <param name="execution">The running job's context, read in the caller's flow; null outside any execution.</param>
    /// <param name="continued">The correlation id of the job a continuation continues, which wins over the running job's.</param>
    private CreatingCall BeginCall(JobContext? execution, string? continued = null)
    {
        // An id another writer stored that no store would take again is not handed on; the job captures its own.
        var inherited = Valid(continued) ?? Valid(execution?.CorrelationId);
        return new CreatingCall(inherited ?? correlation.Capture(), [.. services.GetServices<IEnqueueMiddleware>()]);

        static string? Valid(string? id) =>
            id is not null && NewJob.FindIdentifierProblem(id, NewJob.MaxCorrelationIdLength) is null ? id : null;
    }

    /// <summary>The call's tags, then the job type's, each once in that order.</summary>
    /// <exception cref="ArgumentException">A tag of the call is not valid, or there are too many.</exception>
    private static IReadOnlyList<string> ResolveTags(EnqueueOptions? options, JobMetadata metadata)
    {
        if (options?.Tags is not { } given)
        {
            return metadata.Tags ?? JobTags.None;
        }

        if (JobTags.TryCopy(metadata.Tags is { } typed ? given.Concat(typed) : given, out var tags) is { } problem)
        {
            var source = metadata.Tags is null
                ? $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.Tags)} is"
                : $"{nameof(EnqueueOptions)}.{nameof(EnqueueOptions.Tags)}, with the job type's [Tag] tags after them, are";
            throw new ArgumentException($"{source} not valid, so nothing was stored. {problem} {JobTags.Shape}", nameof(options));
        }

        return tags;
    }

    /// <summary>
    /// Runs every enqueue middleware of the call on the job, in registration order, and returns the tags and parameters
    /// the job is stored with.
    /// </summary>
    /// <exception cref="ArgumentException">The middleware left the job with more tags than a job carries.</exception>
    private async Task<(IReadOnlyList<string> Tags, IReadOnlyDictionary<string, string>? Parameters)> StampAsync(
        object job, JobRegistration registration, string queue, JobId? parentId, CreatingCall call, IReadOnlyList<string> tags, CancellationToken ct)
    {
        var parameters = new JobParameters(serializer, call.Parameters ?? JobParameters.None);
        var context = new EnqueueContext(job, registration.JobType, registration.Name, queue, parentId, call.CorrelationId, tags, parameters);
        foreach (var middleware in call.Middleware)
        {
            await (middleware.OnEnqueueAsync(context, ct) ?? throw new InvalidOperationException(
                $"The enqueue middleware {middleware.GetType().FullName} returned no task from {nameof(IEnqueueMiddleware.OnEnqueueAsync)}, " +
                "so nothing was stored.")).ConfigureAwait(false);
        }

        var stamped = context.TagsToStore;
        if (stamped.Count > NewJob.MaxTagCount)
        {
            throw new ArgumentException(
                $"Job \"{registration.Name}\" would carry {stamped.Count} distinct tags from {nameof(EnqueueOptions)}." +
                $"{nameof(EnqueueOptions.Tags)}, its [Tag] attributes and the enqueue middleware, so nothing was stored; a job " +
                $"carries at most {NewJob.MaxTagCount}.",
                nameof(job));
        }

        // Unchanged by the middleware, the parameters the call started with are stored as they were.
        return (stamped, parameters.TakeChanges() ?? call.Parameters);
    }

    /// <summary>
    /// What every job of one creating call shares, and the job parameters its jobs start with (null for none), which
    /// enqueue middleware sees.
    /// </summary>
    private sealed record CreatingCall(
        string CorrelationId, IReadOnlyList<IEnqueueMiddleware> Middleware, IReadOnlyDictionary<string, string>? Parameters = null);

    /// <summary>One job a creating call has prepared: the store it goes to, the request, its payload's size and its producer span.</summary>
    private sealed record PreparedJob(IJobStore Store, NewJob Request, long PayloadSize, Activity? Producer);
}
