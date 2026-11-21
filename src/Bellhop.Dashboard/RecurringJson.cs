using System.Text.Json;
using Bellhop.Scheduling;

namespace Bellhop.Dashboard;

/// <summary>
/// Writes the recurring jobs list and a trigger's occurrence as the OpenAPI document describes them. Every property is
/// always written, null included; each name is camel case and written without reflection.
/// </summary>
internal static class RecurringJson
{
    /// <summary>The <c>nextRunsProblem</c> of a job whose stored schedule this node cannot evaluate.</summary>
    public const string NextRunsUnavailable =
        "This node cannot evaluate the stored schedule: it is not text this node can read, its time zone is not known to " +
        "this host, or the application's schedule failed. See the server's log at Debug.";

    /// <summary>
    /// The list: each job with its last outcome, and its next runs, each in its own zone's offset, or why there are none.
    /// </summary>
    public static void WriteList(Utf8JsonWriter writer, IReadOnlyList<RecurringJobView> jobs)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("jobs");
        foreach (var view in jobs)
        {
            WriteJob(writer, view);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>A trigger's answer: the occurrence as the store decided it.</summary>
    public static void WriteTriggered(Utf8JsonWriter writer, RecurringOccurrence occurrence)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("occurrence");
        writer.WriteNumber("id", occurrence.Id);
        writer.WriteString("state", OccurrenceStateText(occurrence.State));
        writer.WriteString("scheduledFor", occurrence.ScheduledFor.ToUniversalTime());
        WriteNullable(writer, "jobId", occurrence.JobId?.Value);
        WriteNullable(writer, "skipReason", occurrence.SkipReason is { } reason ? SkipReasonText(reason) : null);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Whether the dashboard offers to edit the job's schedule: the core would refuse an edit of any other.</summary>
    public static bool IsEditable(RecurringJobRecord job) =>
        job.State != RecurringJobState.Orphaned
        && (job.Origin == RecurringJobOrigin.Runtime || (job.Origin == RecurringJobOrigin.Code && job.AllowRuntimeOverride));

    private static void WriteJob(Utf8JsonWriter writer, RecurringJobView view)
    {
        var job = view.Job;
        writer.WriteStartObject();
        writer.WriteString("name", job.Name);
        writer.WriteString("origin", OriginText(job.Origin));
        writer.WriteString("state", StateText(job.State));
        writer.WriteString("jobName", job.JobName);
        writer.WriteString("schedule", job.Schedule);
        writer.WriteString("timeMode", TimeModeText(job.TimeMode));
        writer.WriteString("timeZone", job.TimeMode == TimeMode.Utc ? "UTC" : job.TimeZone ?? string.Empty);
        writer.WriteBoolean("editable", IsEditable(job));
        if (job.NextRunAt is { } nextRunAt)
        {
            writer.WriteString("nextRunAt", nextRunAt.ToUniversalTime());
        }
        else
        {
            writer.WriteNull("nextRunAt");
        }

        writer.WriteStartArray("nextRuns");
        foreach (var run in view.NextRuns)
        {
            writer.WriteStringValue(run);
        }

        writer.WriteEndArray();
        WriteNullable(writer, "nextRunsProblem", view.NextRunsProblem);
        if (view.LastOutcome is { } outcome)
        {
            writer.WriteStartObject("lastOutcome");
            writer.WriteString("kind", OutcomeKindText(outcome.Kind));
            writer.WriteNumber("occurrenceId", outcome.OccurrenceId);
            writer.WriteString("scheduledFor", outcome.ScheduledFor.ToUniversalTime());
            WriteNullable(writer, "jobId", outcome.JobId?.Value);
            WriteNullable(writer, "skipReason", outcome.SkipReason is { } reason ? SkipReasonText(reason) : null);
            writer.WriteString("at", outcome.At.ToUniversalTime());
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("lastOutcome");
        }

        writer.WriteEndObject();
    }

    private static string OriginText(RecurringJobOrigin origin) => origin switch
    {
        RecurringJobOrigin.Code => "code",
        RecurringJobOrigin.Configuration => "configuration",
        RecurringJobOrigin.Runtime => "runtime",
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "The dashboard has no name for this recurring job origin."),
    };

    private static string StateText(RecurringJobState state) => state switch
    {
        RecurringJobState.Active => "active",
        RecurringJobState.Paused => "paused",
        RecurringJobState.Orphaned => "orphaned",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The dashboard has no name for this recurring job state."),
    };

    private static string TimeModeText(TimeMode timeMode) => timeMode switch
    {
        TimeMode.Utc => "utc",
        TimeMode.Local => "local",
        _ => throw new ArgumentOutOfRangeException(nameof(timeMode), timeMode, "The dashboard has no name for this time mode."),
    };

    private static string OutcomeKindText(RecurringJobOutcomeKind kind) => kind switch
    {
        RecurringJobOutcomeKind.Succeeded => "succeeded",
        RecurringJobOutcomeKind.DeadLettered => "deadLettered",
        RecurringJobOutcomeKind.Cancelled => "cancelled",
        RecurringJobOutcomeKind.Skipped => "skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The dashboard has no name for this outcome kind."),
    };

    private static string OccurrenceStateText(RecurringOccurrenceState state) => state switch
    {
        RecurringOccurrenceState.Started => "started",
        RecurringOccurrenceState.Waiting => "waiting",
        RecurringOccurrenceState.Skipped => "skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The dashboard has no name for this occurrence state."),
    };

    private static string SkipReasonText(RecurringOccurrenceSkipReason reason) => reason switch
    {
        RecurringOccurrenceSkipReason.Overlap => "overlap",
        RecurringOccurrenceSkipReason.QueueFull => "queueFull",
        RecurringOccurrenceSkipReason.Paused => "paused",
        RecurringOccurrenceSkipReason.Orphaned => "orphaned",
        RecurringOccurrenceSkipReason.Removed => "removed",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "The dashboard has no name for this skip reason."),
    };

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }
}
