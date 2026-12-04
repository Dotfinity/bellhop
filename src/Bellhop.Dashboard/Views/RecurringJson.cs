using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Dashboard.Views;

/// <summary>
/// Writes the recurring jobs list, a schedule's preview, a job's history and a trigger's occurrence as the OpenAPI
/// document describes them. Every property is
/// always written, null included; each name is camel case and written without reflection.
/// </summary>
internal static class RecurringJson
{
    /// <summary>The <c>nextRunsProblem</c> of a job whose stored schedule this node cannot evaluate.</summary>
    public const string NextRunsUnavailable =
        "This node cannot evaluate the stored schedule: it is not text this node can read, its time zone is not known to " +
        "this host, or the application's schedule failed. See the server's log at Debug.";

    /// <summary>
    /// A page of the list: each job with its last outcome, and its next runs, each in its own zone's offset, or why there
    /// are none; and the name the next page starts after, null on the last page.
    /// </summary>
    public static void WriteList(Utf8JsonWriter writer, IReadOnlyList<RecurringJobView> jobs, string? next)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("jobs");
        foreach (var view in jobs)
        {
            WriteJob(writer, view);
        }

        writer.WriteEndArray();
        if (next is null)
        {
            writer.WriteNull("next");
        }
        else
        {
            writer.WriteString("next", next);
        }

        writer.WriteEndObject();
    }

    /// <summary>One job, as the list writes each: its last outcome, and its next runs, each in its own zone's offset, or why there are none.</summary>
    public static void WriteOne(Utf8JsonWriter writer, RecurringJobView view) => WriteJob(writer, view);

    /// <summary>A schedule's preview: its next runs, each in the zone's offset at that instant, or why there are none.</summary>
    public static void WritePreview(Utf8JsonWriter writer, string timeZone, IReadOnlyList<DateTimeOffset> occurrences)
    {
        writer.WriteStartObject();
        writer.WriteString("timeZone", timeZone);
        writer.WriteStartArray("occurrences");
        foreach (var occurrence in occurrences)
        {
            writer.WriteStringValue(occurrence);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// A recurring job's history: its latest occurrences, newest first, each with its outcome and, once its job has
    /// finished, the run time of the job's latest attempt that ran.
    /// </summary>
    public static void WriteHistory(Utf8JsonWriter writer, string name, IReadOnlyList<RecurringOccurrenceRun> runs)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteStartArray("occurrences");
        foreach (var run in runs)
        {
            var occurrence = run.Occurrence;
            var outcome = HistoryOutcomeText(occurrence.State, run.JobState);
            writer.WriteStartObject();
            writer.WriteNumber("id", occurrence.Id);
            writer.WriteString("state", OccurrenceStateText(occurrence.State));
            writer.WriteString("scheduledFor", occurrence.ScheduledFor.ToUniversalTime());
            WriteNullable(writer, "jobId", occurrence.JobId?.Value);
            WriteNullable(writer, "skipReason", occurrence.SkipReason is { } reason ? SkipReasonText(reason) : null);
            WriteNullable(writer, "jobState", run.JobState is { } state ? JobStateText.ToText(state) : null);
            writer.WriteString("outcome", outcome);
            WriteNullable(writer, "startedAt", run.AttemptStartedAt);
            WriteNullable(writer, "endedAt", run.AttemptEndedAt);
            if (IsFinished(outcome) && run.AttemptStartedAt is { } started && run.AttemptEndedAt is { } ended && ended >= started)
            {
                writer.WriteNumber("durationSeconds", (ended - started).TotalSeconds);
            }
            else
            {
                writer.WriteNull("durationSeconds");
            }

            writer.WriteEndObject();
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
        && (job.Origin == RecurringJobOrigin.Runtime || job.AllowRuntimeOverride);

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
        writer.WriteString("misfirePolicy", MisfirePolicyText(job.MisfirePolicy));
        writer.WriteNumber("maxRunAllOccurrences", job.MaxRunAllOccurrences);
        writer.WriteString("overlapPolicy", OverlapPolicyText(job.OverlapPolicy));
        writer.WriteNumber("maxQueuedOccurrences", job.MaxQueuedOccurrences);
        WriteNullable(writer, "activeFrom", job.ActiveFrom);
        WriteNullable(writer, "activeUntil", job.ActiveUntil);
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

    private static string MisfirePolicyText(MisfirePolicy policy) => policy switch
    {
        MisfirePolicy.RunOnce => "runOnce",
        MisfirePolicy.Skip => "skip",
        MisfirePolicy.RunAll => "runAll",
        _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, "The dashboard has no name for this misfire policy."),
    };

    private static string OverlapPolicyText(OverlapPolicy policy) => policy switch
    {
        OverlapPolicy.Skip => "skip",
        OverlapPolicy.Queue => "queue",
        OverlapPolicy.Allow => "allow",
        OverlapPolicy.CancelPrevious => "cancelPrevious",
        _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, "The dashboard has no name for this overlap policy."),
    };

    // A started occurrence's job may be gone: retention or a delete removes a job, never its occurrence.
    private static string HistoryOutcomeText(RecurringOccurrenceState state, JobState? jobState) => state switch
    {
        RecurringOccurrenceState.Skipped => "skipped",
        RecurringOccurrenceState.Waiting => "waiting",
        RecurringOccurrenceState.Started => jobState switch
        {
            null => "jobRemoved",
            JobState.Succeeded => "succeeded",
            JobState.DeadLettered => "deadLettered",
            JobState.Cancelled => "cancelled",
            _ => "unfinished",
        },
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The dashboard has no name for this occurrence state."),
    };

    private static bool IsFinished(string outcome) => outcome is "succeeded" or "deadLettered" or "cancelled";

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

    private static void WriteNullable(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } at)
        {
            writer.WriteString(name, at.ToUniversalTime());
        }
        else
        {
            writer.WriteNull(name);
        }
    }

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
