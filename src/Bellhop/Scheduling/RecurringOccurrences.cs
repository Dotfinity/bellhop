using System.Text;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// Builds the occurrences of recurring jobs and reports what the store decided about them. The store makes every
/// overlap decision in one atomic write; this class only prepares the request and, once the write has committed, logs
/// it and raises the events of the jobs it enqueued and cancelled.
/// </summary>
internal sealed class RecurringOccurrences(
    JobRegistry jobs,
    JobPayloads payloads,
    NodeIdentity identity,
    JobEventDispatcher events,
    BellhopMetrics metrics,
    CorrelationCapture correlation,
    IOptions<BellhopOptions> bellhopOptions,
    ILogger<RecurringOccurrences> logger)
{
    public const int BatchSize = 1000;

    // The payload of an occurrence whose recurring job has none: the job type's JSON with every member at its default.
    private const string _emptyPayload = "{}";

    /// <summary>
    /// The occurrence a trigger creates for <paramref name="stored"/>: its job built as an enqueue of the stored job type
    /// builds it, with no options, and carrying <paramref name="job"/> in place of the stored payload when given. It is
    /// for <paramref name="scheduledFor"/>, or for the store's time when it is created when that is null. The job carries
    /// its job type's [Tag] tags, and a correlation id captured now as an enqueue with no parent captures one; enqueue
    /// middleware does not run for it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The recurring job's job type is not registered on this node.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="job"/> is not of the recurring job's job type, or the job type's concurrency key cannot be filled
    /// from the payload or a throttle key is not valid.
    /// </exception>
    /// <exception cref="JobPayloadException">
    /// The serializer could not write <paramref name="job"/>, or, for a recurring job with no payload, could not read
    /// the job type from an empty JSON object.
    /// </exception>
    /// <exception cref="JobPayloadTooLargeException">The serialized <paramref name="job"/> is larger than the hard limit.</exception>
    public NewOccurrence Prepare(RecurringJobRecord stored, object? job, DateTimeOffset? scheduledFor = null)
    {
        if (!jobs.TryResolve(stored.JobName, out var registration))
        {
            throw new InvalidOperationException(
                $"The recurring job \"{stored.Name}\" creates the job \"{stored.JobName}\", which is not registered on this node, " +
                "so no occurrence was created. Register its job type in AddBellhop on every node that triggers it.");
        }

        var limits = bellhopOptions.Value;
        var payload = stored.Payload ?? _emptyPayload;
        if (job is null && stored.Payload is null)
        {
            // A job type that cannot be read from it would fail every attempt; the caller hears of it instead.
            payloads.Read(registration, _emptyPayload);
        }
        else if (job is not null)
        {
            if (!jobs.TryGet(job.GetType(), out var own) || own != registration)
            {
                throw new ArgumentException(
                    $"The payload is a {job.GetType().FullName}, but the recurring job \"{stored.Name}\" creates " +
                    $"{registration.JobType.FullName}, so no occurrence was created. Pass an instance of that type, or null for the stored payload.",
                    nameof(job));
            }

            payload = payloads.Write(registration, job);
            var size = (long)Encoding.UTF8.GetByteCount(payload);
            if (size > limits.PayloadHardLimit)
            {
                throw new JobPayloadTooLargeException(registration.Name, size, limits.PayloadHardLimit);
            }
        }

        var metadata = jobs.GetMetadata(registration);
        var (maxAttempts, retryDelays) = JobClient.ResolveRetries(options: null, metadata, limits);
        var (concurrencyKey, rateLimitKey, isLongRunning) = JobClient.ResolveThrottles(options: null, metadata, payload, registration.Name);
        var request = new NewJob(
            registration.Name,
            payload,
            JobClient.ResolveQueue(options: null, metadata, registration.Name),
            metadata.Priority ?? 0,
            maxAttempts: maxAttempts,
            retryDelays: retryDelays,
            timeout: JobClient.ResolveTimeout(options: null, metadata, limits),
            concurrencyKey: concurrencyKey,
            rateLimitKey: rateLimitKey,
            isLongRunning: isLongRunning,
            tags: metadata.Tags,
            correlationId: correlation.Capture());
        return new NewOccurrence(stored.Name, request, stored.OverlapPolicy, stored.MaxQueuedOccurrences, scheduledFor);
    }

    /// <summary>
    /// Starts, in the store, the waiting occurrences whose turn has come, skips those whose recurring job is no longer
    /// stored, and reports each.
    /// </summary>
    /// <returns>How many occurrences started or were skipped.</returns>
    public async Task<int> StartWaitingAsync(IJobStore store, CancellationToken ct)
    {
        var started = await store.StartWaitingOccurrencesAsync(BatchSize, identity.Id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from StartWaitingOccurrencesAsync; it must return the occurrences it started.");
        foreach (var decision in started)
        {
            await ReportAsync(store, decision, ct).ConfigureAwait(false);
        }

        return started.Count;
    }

    /// <summary>
    /// Logs what a committed write decided and raises the events of the jobs it enqueued and cancelled, each once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store's answer breaks the contract.</exception>
    public async Task ReportAsync(IJobStore store, OccurrenceDecision decision, CancellationToken ct)
    {
        var occurrence = decision.Occurrence;
        switch (occurrence.State)
        {
            case RecurringOccurrenceState.Started when decision.Job is { } job:
                BellhopLog.RecurringOccurrenceStarted(logger, occurrence.Id, occurrence.RecurringJobName, occurrence.ScheduledFor, job.Id, job.Name);
                metrics.Enqueued(job.Name, job.Queue);
                await events.EnqueuedAsync(
                    new JobEvent { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = identity.Id }, ct).ConfigureAwait(false);
                break;
            case RecurringOccurrenceState.Started:
                throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} reported occurrence {occurrence.Id} of the recurring job " +
                    $"\"{occurrence.RecurringJobName}\" as started without the job it enqueued; it must return that job.");
            case RecurringOccurrenceState.Waiting:
                BellhopLog.RecurringOccurrenceWaiting(logger, occurrence.Id, occurrence.RecurringJobName, occurrence.ScheduledFor);
                break;
            case RecurringOccurrenceState.Skipped when occurrence.SkipReason == RecurringOccurrenceSkipReason.Removed:
                BellhopLog.WaitingOccurrenceDropped(logger, occurrence.Id, occurrence.RecurringJobName, occurrence.ScheduledFor);
                break;
            default:
                BellhopLog.RecurringOccurrenceSkipped(logger, occurrence.Id, occurrence.RecurringJobName, occurrence.ScheduledFor, occurrence.SkipReason);
                break;
        }

        foreach (var cancellation in decision.Cancellations)
        {
            await ReportAsync(occurrence, cancellation, ct).ConfigureAwait(false);
        }
    }

    private async Task ReportAsync(RecurringOccurrence occurrence, JobCancellation cancellation, CancellationToken ct)
    {
        if (cancellation is not { Changed: true, Job: var job })
        {
            return;
        }

        if (job.State != JobState.Cancelled)
        {
            BellhopLog.RecurringPreviousCancellationRequested(
                logger, job.Id, job.Name, job.LeaseOwner, occurrence.RecurringJobName, occurrence.Id);
            return;
        }

        // Only an Unroutable job is superseded: for overlap it is finished, so CancelPrevious never cancels one.
        if (cancellation.PreviousState == JobState.Unroutable)
        {
            BellhopLog.RecurringJobSuperseded(logger, job.Id, job.Name, occurrence.RecurringJobName, occurrence.Id);
        }
        else
        {
            BellhopLog.RecurringPreviousCancelled(logger, job.Id, job.Name, cancellation.PreviousState, occurrence.RecurringJobName, occurrence.Id);
        }

        await events.CancelledAsync(
            new JobEvent { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = identity.Id }, ct).ConfigureAwait(false);
    }
}
