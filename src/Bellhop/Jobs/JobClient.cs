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
    BellhopTracing tracing,
    BellhopMetrics metrics,
    IOptions<BellhopOptions> bellhopOptions,
    BellhopRegistration bellhop,
    IServiceProvider services,
    ILogger<JobClient> logger) : IJobClient
{
    // Each page is read, then requeued job by job, so a page holds no lock and a large set is never one transaction.
    private const int BulkRequeuePageSize = 100;

    public Task<EnqueueResult> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, typeof(TJob), options, at: null, delay: null, ct);

    public Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, DateTimeOffset at, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, typeof(TJob), options, at, delay: null, ct);

    public Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, TimeSpan delay, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, typeof(TJob), options, at: null, delay, ct);

    public async Task<JobInfo?> GetAsync(JobId jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        var store = node.Get();
        try
        {
            return await store.GetJobAsync(jobId, ct).ConfigureAwait(false);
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

        if (cancellation is not { Job: var job, Changed: var changed })
        {
            return null;
        }

        if (changed && job.State == JobState.Cancelled)
        {
            BellhopLog.JobCancelled(logger, job.Id, job.Name, cancellation.PreviousState, identity.Id);
            await events.CancelledAsync(
                new JobEvent { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = identity.Id }, ct).ConfigureAwait(false);
        }
        else if (changed)
        {
            BellhopLog.JobCancellationRequested(logger, job.Id, job.Name, job.LeaseOwner, job.Attempt);
        }

        return job.State;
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
                pageSize = (int)Math.Min(BulkRequeuePageSize, remaining + 1);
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
        JobInfo? job;
        try
        {
            job = await store.DeleteJobAsync(jobId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
        {
            BellhopLog.JobDeleteFailed(logger, jobId, exception);
            throw;
        }

        if (job is null)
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

        BellhopLog.JobDeleted(logger, job.Id, job.Name, job.State, identity.Id);
        return true;
    }

    private async Task<EnqueueResult> CreateAsync(object job, Type declaredType, EnqueueOptions? options, DateTimeOffset? at, TimeSpan? delay, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ct.ThrowIfCancellationRequested();

        // Read in the caller's flow, before any await: a job created during an execution is that execution's child.
        var parent = running.JobContext;

        var registration = FindRegistration(job.GetType(), declaredType);
        RejectUnsupported(options);
        var metadata = jobs.GetMetadata(registration);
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

        JobId created;
        var producer = tracing.StartSend(
            at is null && delay is null ? TelemetryNames.Enqueue : TelemetryNames.Schedule, registration.Name, queue, parent);
        try
        {
            if (options?.Transaction is not null)
            {
                var capabilities = await CallStoreAsync(() => store.GetCapabilitiesAsync(ct), registration.Name, queue, ct).ConfigureAwait(false);
                RejectTransaction(store, capabilities);
            }

            var (traceParent, traceState) = BellhopTracing.ContextToStore(producer, parent);
            var request = new NewJob(
                registration.Name,
                payload,
                queue,
                options?.Priority ?? metadata.Priority ?? 0,
                at,
                delay,
                parent?.JobId,
                traceParent,
                traceState,
                maxAttempts,
                retryDelays,
                timeout,
                uniqueKey,
                duplicatePolicy);
            var creation = await CallStoreAsync(
                async () => await store.CreateJobAsync(request, identity.Id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no id from CreateJobAsync; it must return the new job's id, " +
                    "or the id of the active job that holds its unique key."),
                registration.Name,
                queue,
                ct,
                isRejection: exception => exception is NotSupportedException || (delay is not null && exception is ArgumentOutOfRangeException))
                .ConfigureAwait(false);

            var id = creation.JobId;
            producer?.SetTag(TelemetryNames.MessageId, id.Value);
            switch (creation.Outcome)
            {
                case not JobCreationOutcome.Created when uniqueKey is null:
                    throw new InvalidOperationException(
                        $"The store {store.GetType().FullName} reported job {id} as holding the unique key of a job that has none; " +
                        "it must store a job without a unique key.");
                case JobCreationOutcome.Rescheduled when duplicatePolicy != DuplicatePolicy.ReplaceSchedule || (at is null && delay is null):
                    throw new InvalidOperationException(
                        $"The store {store.GetType().FullName} reported job {id} as rescheduled for a call that cannot move a job's time; " +
                        $"it must reschedule only for a call with a time or a delay under {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.ReplaceSchedule)}.");
                case JobCreationOutcome.Duplicate when duplicatePolicy == DuplicatePolicy.Error:
                    BellhopLog.DuplicateJobRejected(logger, registration.Name, id);
                    throw new DuplicateJobException(registration.Name, uniqueKey, id);
                case JobCreationOutcome.Duplicate:
                    BellhopLog.DuplicateJobIgnored(logger, registration.Name, id, duplicatePolicy);
                    return new EnqueueResult(id, WasDuplicate: true);
                case JobCreationOutcome.Rescheduled:
                    BellhopLog.DuplicateJobRescheduled(logger, registration.Name, id);
                    return new EnqueueResult(id, WasDuplicate: true);
            }

            if (size > limits.PayloadSoftLimit)
            {
                BellhopLog.PayloadAboveSoftLimit(logger, id, registration.Name, size, limits.PayloadSoftLimit);
            }

            metrics.Enqueued(registration.Name, queue);
            await events.EnqueuedAsync(
                new JobEvent { JobId = id, JobName = registration.Name, Queue = queue, Attempt = 0, Node = identity.Id }, ct).ConfigureAwait(false);
            created = id;
        }
        catch (Exception exception)
        {
            BellhopTracing.Failed(producer, exception);
            throw;
        }
        finally
        {
            tracing.End(producer);
        }

        // Only an enqueue: a schedule call stores the job without running it, whatever its time. Resolved here, as only
        // Inline execution registers the runner.
        if (bellhop.RunsJobsInline && at is null && delay is null)
        {
            await services.GetRequiredService<InlineRunner>().RunEnqueuedAsync(store, created, registration.Name, queue, ct).ConfigureAwait(false);
        }

        return new EnqueueResult(created, WasDuplicate: false);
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
    private async Task<T> CallStoreAsync<T>(
        Func<Task<T>> call, string jobName, string queue, CancellationToken ct, Func<Exception, bool>? isRejection = null)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct) && isRejection?.Invoke(exception) != true)
        {
            BellhopLog.JobCreationFailed(logger, jobName, queue, exception);
            throw;
        }
    }

    private static void RejectTransaction(IJobStore store, StoreCapabilities capabilities)
    {
        if (!capabilities.HasFlag(StoreCapabilities.TransactionalEnqueue))
        {
            throw new NotSupportedException(
                $"The store {store.GetType().FullName} does not support transactional enqueue " +
                $"({nameof(StoreCapabilities)}.{nameof(StoreCapabilities.TransactionalEnqueue)}), so a job cannot be created " +
                $"inside a database transaction on it, and nothing was stored. Leave {nameof(EnqueueOptions)}." +
                $"{nameof(EnqueueOptions.Transaction)} unset, or use a store whose capabilities include it.");
        }

        throw new NotSupportedException(
            $"The store {store.GetType().FullName} supports transactional enqueue, but this version of Bellhop cannot pass " +
            $"a transaction to a store yet, so nothing was stored. Leave {nameof(EnqueueOptions)}." +
            $"{nameof(EnqueueOptions.Transaction)} unset.");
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

    private static void RejectUnsupported(EnqueueOptions? enqueue)
    {
        if (enqueue is null)
        {
            return;
        }

        var unsupported = new List<string>();
        if (enqueue.Tags is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.Tags));
        }

        if (enqueue.ConcurrencyKey is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.ConcurrencyKey));
        }

        if (unsupported.Count > 0)
        {
            throw new NotSupportedException(
                $"This preview of Bellhop does not support {string.Join(", ", unsupported.Select(name => $"{nameof(EnqueueOptions)}.{name}"))} " +
                "yet, so nothing was stored rather than the setting being ignored. Leave it unset.");
        }
    }

}
