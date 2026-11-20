using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Telemetry;

/// <summary>
/// The spans of one Bellhop instance, from its own activity source named "Bellhop", following the OpenTelemetry
/// messaging conventions: a producer span for each enqueue or schedule call, and a consumer span for each execution,
/// whose parent is the producer span whose context the job stored, and which also links to it.
/// </summary>
/// <remarks>
/// Spans carry the queue, the job's name, id and attempt, and on failure the exception's type, never a payload, a
/// parameter, a unique key or an exception's message. They leave the process only through the exporters the
/// application configures. With no listener on the source, nothing is created. A listener that throws loses its span
/// and is logged; the call or the execution goes on.
/// </remarks>
internal sealed class BellhopTracing(ListenerFailures failures) : IDisposable
{
    private readonly ActivitySource _source = new(new ActivitySourceOptions(TelemetryNames.Source)
    {
        Version = typeof(BellhopTracing).Assembly.GetName().Version?.ToString(),
        TelemetrySchemaUrl = TelemetryNames.SchemaUrl,
    });

    /// <summary>
    /// Starts the producer span of a call that creates a job, as the current activity. Its parent is the running job's
    /// execution when the call is made during one, and the caller's current activity otherwise.
    /// </summary>
    /// <param name="operation">The operation: <see cref="TelemetryNames.Enqueue"/> or <see cref="TelemetryNames.Schedule"/>.</param>
    /// <param name="jobName">The name of the job the call creates.</param>
    /// <param name="queue">The queue the job is created in.</param>
    /// <param name="running">The job whose execution makes the call; null outside any execution.</param>
    /// <returns>The span; null when nothing listens to the source or a sampler dropped it.</returns>
    public Activity? StartSend(string operation, string jobName, string queue, JobContext? running)
    {
        if (!_source.HasListeners())
        {
            return null;
        }

        var parent = running is null || InRunningTrace(running) ? default : running.TraceContext;
        try
        {
            return _source.StartActivity(
                $"{operation} {queue}",
                ActivityKind.Producer,
                parent,
                [
                    new(TelemetryNames.MessagingSystem, TelemetryNames.System),
                    new(TelemetryNames.OperationName, operation),
                    new(TelemetryNames.OperationType, TelemetryNames.Send),
                    new(TelemetryNames.Destination, queue),
                    new(TelemetryNames.JobName, jobName),
                ]);
        }
        catch (Exception exception)
        {
            failures.Report($"the {operation} span", exception);
            return null;
        }
    }

    /// <summary>
    /// Starts the consumer span of one execution, as the current activity: a child of <paramref name="stored"/>, the
    /// trace context stored on the job, linked to it too, and otherwise of the current activity, which the caller clears
    /// so that a job that stored none runs in a new trace.
    /// </summary>
    /// <returns>The span; null when nothing listens to the source or a sampler dropped it.</returns>
    public Activity? StartProcess(JobInfo job, ActivityContext stored)
    {
        if (!_source.HasListeners())
        {
            return null;
        }

        try
        {
            return _source.StartActivity(
                $"{TelemetryNames.Process} {job.Queue}",
                ActivityKind.Consumer,
                stored,
                [
                    new(TelemetryNames.MessagingSystem, TelemetryNames.System),
                    new(TelemetryNames.OperationName, TelemetryNames.Process),
                    new(TelemetryNames.OperationType, TelemetryNames.Process),
                    new(TelemetryNames.Destination, job.Queue),
                    new(TelemetryNames.MessageId, job.Id.Value),
                    new(TelemetryNames.JobName, job.Name),
                    new(TelemetryNames.Attempt, job.Attempt),
                ],
                stored == default ? null : [new ActivityLink(stored)]);
        }
        catch (Exception exception)
        {
            failures.Report("the process span", exception);
            return null;
        }
    }

    /// <summary>Ends a span this class started, if any.</summary>
    public void End(Activity? activity)
    {
        if (activity is null)
        {
            return;
        }

        try
        {
            activity.Dispose();
        }
        catch (Exception exception)
        {
            failures.Report($"the end of the {activity.DisplayName} span", exception);
        }
    }

    /// <summary>
    /// The trace context a new job stores: its producer span's; without one, the running job's when it is created during
    /// an execution (or the caller's activity inside that execution's trace), and the caller's activity otherwise.
    /// </summary>
    public static (string? TraceParent, string? TraceState) ContextToStore(Activity? producer, JobContext? running)
    {
        var context = producer is { IdFormat: ActivityIdFormat.W3C } ? producer.Context
            : running is null || running.TraceContext == default || InRunningTrace(running) ? Ambient()
            : running.TraceContext;

        var (traceParent, traceState) = TraceContextText.Format(context);

        // Another library's tracestate may be one no store can keep; the job keeps its trace without it.
        return (traceParent, TraceContextText.FindTraceStateProblem(traceState) is null ? traceState : null);
    }

    /// <summary>Marks a span failed with the exception's type, leaving out its message, which may quote job data.</summary>
    public static void Failed(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(TelemetryNames.ErrorType, ErrorType(exception));
        activity.SetStatus(ActivityStatusCode.Error);
    }

    /// <summary>The <c>error.type</c> of a failure: the exception's full type name.</summary>
    public static string ErrorType(Exception exception) => exception.GetType().FullName ?? exception.GetType().Name;

    public void Dispose() => _source.Dispose();

    // Only a W3C context can be stored; an activity in the hierarchical format has no trace id to store.
    private static ActivityContext Ambient() =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current.Context : default;

    // Spans the handler made within its execution, the consumer span among them, are the running job's trace.
    private static bool InRunningTrace(JobContext running) =>
        running.TraceContext != default && Activity.Current is { IdFormat: ActivityIdFormat.W3C } current &&
        current.TraceId == running.TraceContext.TraceId;
}
