using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop;

internal sealed class JobClient(
    JobRegistry jobs,
    JobPayloads payloads,
    NodeStore node,
    IOptions<BellhopOptions> bellhopOptions,
    ILogger<JobClient> logger) : IJobClient
{
    public Task<JobId> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, options, at: null, delay: null, ct);

    public Task<JobId> ScheduleAsync<TJob>(TJob job, DateTimeOffset at, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, options, at, delay: null, ct);

    public Task<JobId> ScheduleAsync<TJob>(TJob job, TimeSpan delay, EnqueueOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        CreateAsync(job, options, at: null, delay, ct);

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

    private async Task<JobId> CreateAsync(object job, EnqueueOptions? options, DateTimeOffset? at, TimeSpan? delay, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ct.ThrowIfCancellationRequested();

        // The runtime type: a job passed as a base type or interface still has to be the registered type itself.
        if (!jobs.TryGet(job.GetType(), out var registration))
        {
            throw new InvalidOperationException(
                $"The job type {job.GetType().FullName} is not registered, so it cannot be enqueued. Register it with " +
                $"AddJob<{job.GetType().Name}, THandler>() or AddJobsFromAssemblyContaining<T>() in AddBellhop.");
        }

        RejectUnsupported(options);
        var metadata = jobs.GetMetadata(registration);
        var queue = options?.Queue ?? metadata.Queue ?? BellhopWorkerOptions.DefaultQueue;
        if (!JobMetadataRules.IsValidIdentifier(queue))
        {
            throw new ArgumentException(
                $"EnqueueOptions.Queue is {JobMetadataRules.Quote(queue)}; a queue name must not be blank or start or end with whitespace.",
                nameof(options));
        }

        var store = node.Get();
        var limits = bellhopOptions.Value;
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

        if (options?.Transaction is not null)
        {
            var capabilities = await CallStoreAsync(() => store.GetCapabilitiesAsync(ct), registration.Name, queue, ct).ConfigureAwait(false);
            RejectTransaction(store, capabilities);
        }

        var request = new NewJob(registration.Name, payload, queue, options?.Priority ?? metadata.Priority ?? 0, at, delay);
        var id = await CallStoreAsync(
            async () => await store.CreateJobAsync(request, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no id from CreateJobAsync; it must return the new job's id."),
            registration.Name,
            queue,
            ct).ConfigureAwait(false);

        if (size > limits.PayloadSoftLimit)
        {
            BellhopLog.PayloadAboveSoftLimit(logger, id, registration.Name, size, limits.PayloadSoftLimit);
        }

        return id;
    }

    private static bool IsCallersCancellation(Exception exception, CancellationToken ct) =>
        exception is OperationCanceledException && ct.IsCancellationRequested;

    private async Task<T> CallStoreAsync<T>(Func<Task<T>> call, string jobName, string queue, CancellationToken ct)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct))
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

    private static void RejectUnsupported(EnqueueOptions? enqueue)
    {
        if (enqueue is null)
        {
            return;
        }

        var unsupported = new List<string>();
        if (enqueue.UniqueKey is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.UniqueKey));
        }

        if (enqueue.DuplicatePolicy is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.DuplicatePolicy));
        }

        if (enqueue.Tags is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.Tags));
        }

        if (enqueue.Timeout is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.Timeout));
        }

        if (enqueue.MaxAttempts is not null)
        {
            unsupported.Add(nameof(EnqueueOptions.MaxAttempts));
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
