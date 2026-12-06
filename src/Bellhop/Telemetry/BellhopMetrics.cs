using System.Diagnostics;
using System.Diagnostics.Metrics;
using Bellhop.Jobs;

namespace Bellhop.Telemetry;

/// <summary>
/// The instruments of one Bellhop instance, on its own meter named "Bellhop": created by the host's IMeterFactory when
/// it has one, so a listener tells two instances in a process apart by <see cref="Meter.Scope"/>, and owned and
/// disposed here otherwise.
/// </summary>
/// <remarks>
/// <para>
/// Counters count what this node did, once each, after the store write committed: jobs it enqueued (an enqueue or
/// schedule call that stored a new job, or a recurring occurrence it started), attempts it claimed (started), jobs it
/// marked succeeded, attempts that failed (the handler threw or timed out, whatever came of it), failures it scheduled
/// a retry for (retried), jobs it dead-lettered, attempts interrupted without an outcome (an expired lease this node
/// recovered, or a job it handed back at shutdown), jobs its retention cleanup removed and notification deliveries it
/// marked failed.
/// </para>
/// <para>
/// Measurements are tagged with the queue (<c>messaging.destination.name</c>) and the job's name, and a failure with
/// its exception's type, and a failed notification delivery with its rule's and its channel's names; never a payload,
/// a parameter, a unique key, a tag, a job id or a channel's URL. With no listener on an instrument, recording it costs
/// only that check. A listener that throws loses its measurement and is logged; the
/// job goes on.
/// </para>
/// </remarks>
internal sealed class BellhopMetrics : IDisposable
{
    // From 5 ms to 2 hours: jobs run from milliseconds to hours, and wait from nothing to an outage's length.
    private static readonly InstrumentAdvice<double> _secondsAdvice = new()
    {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600, 7200],
    };

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _enqueued;
    private readonly Counter<long> _started;
    private readonly Counter<long> _succeeded;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _retried;
    private readonly Counter<long> _deadLettered;
    private readonly Counter<long> _interrupted;
    private readonly Counter<long> _removed;
    private readonly Counter<long> _notificationsFailed;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _schedulingLag;
    private readonly QueueDepths _depths;
    private readonly ListenerFailures _failures;
    private Func<int>? _running;

    public BellhopMetrics(QueueDepths depths, ListenerFailures failures, IMeterFactory? meterFactory = null)
    {
        _depths = depths;
        _failures = failures;
        var options = new MeterOptions(TelemetryNames.Source)
        {
            Version = typeof(BellhopMetrics).Assembly.GetName().Version?.ToString(),
            TelemetrySchemaUrl = TelemetryNames.SchemaUrl,
        };
        _ownsMeter = meterFactory is null;
        _meter = meterFactory?.Create(options) ?? new Meter(options);

        _enqueued = Counter("bellhop.jobs.enqueued", "Jobs this node created: enqueued, scheduled, or started as a recurring occurrence.");
        _started = Counter("bellhop.jobs.started", "Attempts this node claimed to run.");
        _succeeded = Counter("bellhop.jobs.succeeded", "Jobs this node marked succeeded.");
        _failed = Counter("bellhop.jobs.failed", "Attempts on this node whose handler threw or timed out.");
        _retried = Counter("bellhop.jobs.retried", "Failed attempts on this node that were scheduled to be retried.");
        _deadLettered = Counter("bellhop.jobs.dead_lettered", "Jobs this node dead-lettered.");
        _interrupted = Counter("bellhop.jobs.interrupted", "Attempts that ended without an outcome: a lease this node recovered once it expired, or a job it handed back at shutdown.");
        _removed = Counter("bellhop.jobs.removed", "Finished jobs this node's retention cleanup removed.");
        _notificationsFailed = _meter.CreateCounter<long>(
            "bellhop.notifications.failed", "{delivery}", "Notification deliveries this node marked failed.");
        _duration = _meter.CreateHistogram(
            "bellhop.jobs.execution.duration", "s", "How long each execution's middleware and handler ran on this node.", advice: _secondsAdvice);
        _schedulingLag = _meter.CreateHistogram(
            "bellhop.jobs.scheduling_lag", "s", "How long each job this node claimed had waited, enqueued, for the claim, by the store's clock.", advice: _secondsAdvice);
        _meter.CreateObservableGauge(
            "bellhop.queue.depth", depths.Read, "{job}", "Jobs enqueued and waiting to be claimed in each queue, as this node last read the store.");
        _meter.CreateObservableGauge(
            "bellhop.workers.active", ReadActiveWorkers, "{worker}", "Jobs this node's worker is running now, from the claim until the outcome is written.");
    }

    /// <summary>
    /// Lets the active-workers gauge read how many jobs this node's worker runs, once it has started, and the queue-depth
    /// gauge report the queues it claims from even while they are empty.
    /// </summary>
    public void ObserveWorker(IReadOnlyList<string> queues, Func<int> running)
    {
        _depths.Include(queues);
        Volatile.Write(ref _running, running);
    }

    public void Enqueued(string jobName, string queue) => Add(_enqueued, jobName, queue);

    public void Started(JobInfo job, TimeSpan waited)
    {
        Add(_started, job.Name, job.Queue);
        if (_schedulingLag.Enabled)
        {
            Record(_schedulingLag, waited, Tags(job.Name, job.Queue));
        }
    }

    public void Succeeded(JobInfo job) => Add(_succeeded, job.Name, job.Queue);

    /// <summary>Counts an attempt whose handler threw or timed out.</summary>
    public void AttemptFailed(JobInfo job, Exception exception)
    {
        if (_failed.Enabled)
        {
            var tags = Tags(job.Name, job.Queue);
            tags.Add(TelemetryNames.ErrorType, BellhopTracing.ErrorType(exception));
            Add(_failed, tags);
        }
    }

    public void Retried(JobInfo job) => Add(_retried, job.Name, job.Queue);

    public void DeadLettered(JobInfo job) => Add(_deadLettered, job.Name, job.Queue);

    public void Interrupted(JobInfo job) => Add(_interrupted, job.Name, job.Queue);

    public void Removed(JobInfo job)
    {
        if (_removed.Enabled)
        {
            var tags = Tags(job.Name, job.Queue);
            tags.Add(TelemetryNames.State, StateName(job.State));
            Add(_removed, tags);
        }
    }

    /// <summary>Counts a notification delivery this node marked failed, once the write landed.</summary>
    public void NotificationFailed(string rule, string channel)
    {
        if (_notificationsFailed.Enabled)
        {
            Add(_notificationsFailed, new TagList { { TelemetryNames.NotificationRule, rule }, { TelemetryNames.NotificationChannel, channel } });
        }
    }

    /// <summary>Records how long an execution ran; <paramref name="failure"/> is set when its attempt failed.</summary>
    public void ExecutionEnded(JobInfo job, TimeSpan duration, Exception? failure)
    {
        if (_duration.Enabled)
        {
            var tags = Tags(job.Name, job.Queue);
            if (failure is not null)
            {
                tags.Add(TelemetryNames.ErrorType, BellhopTracing.ErrorType(failure));
            }

            Record(_duration, duration, tags);
        }
    }

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }

    private Counter<long> Counter(string name, string description) => _meter.CreateCounter<long>(name, "{job}", description);

    private void Add(Counter<long> counter, string jobName, string queue)
    {
        if (counter.Enabled)
        {
            Add(counter, Tags(jobName, queue));
        }
    }

#pragma warning disable RCS1242 // Only passed on to the instrument's own in parameter, so nothing copies it.
    private void Add(Counter<long> counter, in TagList tags)
#pragma warning restore RCS1242
    {
        try
        {
            counter.Add(1, tags);
        }
        catch (Exception exception)
        {
            _failures.Report(counter.Name, exception);
        }
    }

#pragma warning disable RCS1242 // Only passed on to the instrument's own in parameter, so nothing copies it.
    private void Record(Histogram<double> histogram, TimeSpan value, in TagList tags)
#pragma warning restore RCS1242
    {
        try
        {
            histogram.Record(value.TotalSeconds, tags);
        }
        catch (Exception exception)
        {
            _failures.Report(histogram.Name, exception);
        }
    }

    private static TagList Tags(string jobName, string queue) =>
        new() { { TelemetryNames.Destination, queue }, { TelemetryNames.JobName, jobName } };

    private static string StateName(JobState state) => state switch
    {
        JobState.Succeeded => "succeeded",
        JobState.Cancelled => "cancelled",
        JobState.DeadLettered => "dead_lettered",
        _ => throw new UnreachableException($"Retention removes only finished jobs, not a {state} one."),
    };

    private IEnumerable<Measurement<int>> ReadActiveWorkers() =>
        Volatile.Read(ref _running) is { } running ? [new Measurement<int>(running())] : [];
}
