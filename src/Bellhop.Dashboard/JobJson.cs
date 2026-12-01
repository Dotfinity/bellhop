using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Dashboard;

/// <summary>
/// Writes the jobs list and a job's detail as the OpenAPI document describes them. Every property is always written,
/// null included, and every time in UTC.
/// </summary>
internal static class JobJson
{
    /// <summary>The jobs list's page: at most <paramref name="limit"/> jobs, and the cursor of the next page when more were read.</summary>
    public static void WriteList(Utf8JsonWriter writer, IReadOnlyList<JobSummary> jobs, int limit)
    {
        var shown = Math.Min(jobs.Count, limit);
        writer.WriteStartObject();
        writer.WriteStartArray("jobs");
        for (var i = 0; i < shown; i++)
        {
            WriteSummary(writer, jobs[i]);
        }

        writer.WriteEndArray();
        WriteNullable(writer, "next", jobs.Count > limit ? jobs[shown - 1].Id.Value : null);
        writer.WriteEndObject();
    }

    /// <summary>
    /// A job's detail; <paramref name="children"/> may hold one more than <paramref name="maxChildren"/>, which only says
    /// more follow. <paramref name="mask"/> masks the payload's [Sensitive] members, and their values wherever else the
    /// detail writes free text: the parameters' values, the attempts' failures, the progress message and the log lines.
    /// </summary>
    public static void WriteDetail(
        Utf8JsonWriter writer,
        JobInfo job,
        IReadOnlyList<JobTransition> history,
        JobLog log,
        IReadOnlyList<JobSummary> children,
        int maxChildren,
        PayloadMask mask)
    {
        var masker = mask.IsEmpty ? null : mask.MaskerFor(job.Payload);
        writer.WriteStartObject();
        WriteSummaryProperties(writer, Summarize(job));
        writer.WriteBoolean("cancellationRequested", job.CancellationRequested);

        // A string, never raw JSON, so a payload that is not valid JSON cannot break the response. An HTTP job's is masked
        // by its job name, not its registration, which a dashboard-only node may not have.
        writer.WriteString("payload", job.Name == HttpRequestJob.JobName ? HttpJobMasking.MaskPayload(job.Payload) : mask.MaskJson(job.Payload));

        writer.WriteStartArray("parameters");
        foreach (var parameter in job.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("key", parameter.Key);
            writer.WriteString("value", Masked(masker, parameter.Value));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WriteStartArray("tags");
        foreach (var tag in job.Tags ?? [])
        {
            writer.WriteStringValue(tag);
        }

        writer.WriteEndArray();
        WriteNullable(writer, "correlationId", job.CorrelationId);

        // The tracestate is left out: vendors put what they like in it.
        WriteNullable(writer, "traceParent", job.TraceParent);
        WriteNullable(writer, "traceId", TraceContextText.FindTraceId(job.TraceParent));

        writer.WriteStartArray("timeline");
        foreach (var transition in history)
        {
            WriteTransition(writer, transition);
        }

        writer.WriteEndArray();

        writer.WriteStartArray("attempts");
        foreach (var attempt in JobAttempts.From(history, job.State))
        {
            WriteAttempt(writer, attempt, masker);
        }

        writer.WriteEndArray();
        WriteProgress(writer, job.Progress, masker);
        WriteLog(writer, log, masker);

        writer.WriteStartArray("children");
        for (var i = 0; i < Math.Min(children.Count, maxChildren); i++)
        {
            WriteSummary(writer, children[i]);
        }

        writer.WriteEndArray();
        writer.WriteBoolean("moreChildren", children.Count > maxChildren);
        writer.WriteEndObject();
    }

    private static void WriteSummary(Utf8JsonWriter writer, JobSummary job)
    {
        writer.WriteStartObject();
        WriteSummaryProperties(writer, job);
        writer.WriteEndObject();
    }

    private static JobSummary Summarize(JobInfo job) => new()
    {
        Id = job.Id,
        Name = job.Name,
        State = job.State,
        Queue = job.Queue,
        Priority = job.Priority,
        CreatedAt = job.CreatedAt,
        ScheduledAt = job.ScheduledAt,
        RetryAt = job.RetryAt,
        Attempt = job.Attempt,
        MaxAttempts = job.MaxAttempts,
        ParentId = job.ParentId,
    };

    private static void WriteSummaryProperties(Utf8JsonWriter writer, JobSummary job)
    {
        writer.WriteString("id", job.Id.Value);
        writer.WriteString("name", job.Name);
        writer.WriteString("queue", job.Queue);
        writer.WriteString("state", JobStateText.ToText(job.State));
        writer.WriteNumber("priority", job.Priority);
        writer.WriteNumber("attempt", job.Attempt);
        writer.WriteNumber("maxAttempts", job.MaxAttempts);
        writer.WriteString("createdAt", job.CreatedAt.ToUniversalTime());
        WriteNullable(writer, "scheduledAt", job.ScheduledAt);
        WriteNullable(writer, "retryAt", job.RetryAt);
        WriteNullable(writer, "parentId", job.ParentId?.Value);
    }

    private static void WriteTransition(Utf8JsonWriter writer, JobTransition transition)
    {
        writer.WriteStartObject();
        WriteNullable(writer, "from", transition.From is { } from ? JobStateText.ToText(from) : null);
        writer.WriteString("to", JobStateText.ToText(transition.To));
        writer.WriteString("at", transition.At.ToUniversalTime());
        writer.WriteString("node", transition.Node);
        writer.WriteString("reason", JobTransitionReasonText.ToText(transition.Reason));
        writer.WriteEndObject();
    }

    private static void WriteAttempt(Utf8JsonWriter writer, JobAttempt attempt, SensitiveValueMasker? masker)
    {
        writer.WriteStartObject();
        writer.WriteNumber("number", attempt.Number);
        writer.WriteString("node", attempt.Node);
        WriteNullable(writer, "startedAt", attempt.StartedAt);
        WriteNullable(writer, "endedAt", attempt.EndedAt);
        writer.WriteString("outcome", attempt.Outcome);
        WriteNullable(writer, "reason", attempt.Reason is { } reason ? JobTransitionReasonText.ToText(reason) : null);
        if (attempt.Failure is { } failure)
        {
            writer.WriteStartObject("failure");
            writer.WriteString("exceptionType", failure.ExceptionType);
            writer.WriteString("message", Masked(masker, failure.Message));
            writer.WriteString("stackTrace", Masked(masker, failure.StackTrace));
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("failure");
        }

        WriteNullable(writer, "detachment", attempt.Detachment switch
        {
            null => null,
            AttemptDetachment.Abandoned => "abandoned",
            AttemptDetachment.LeaseLost => "leaseLost",
            var unknown => throw new ArgumentOutOfRangeException(nameof(attempt), unknown, "The dashboard has no name for this detachment."),
        });
        writer.WriteEndObject();
    }

    private static void WriteProgress(Utf8JsonWriter writer, JobProgress? progress, SensitiveValueMasker? masker)
    {
        if (progress is null)
        {
            writer.WriteNull("progress");
            return;
        }

        // A store that holds a fraction no report can make answers like any value this dashboard does not know.
        if (!double.IsFinite(progress.Fraction) || progress.Fraction is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(progress), progress.Fraction, "The progress is not a fraction from 0 to 1.");
        }

        writer.WriteStartObject("progress");
        writer.WriteNumber("fraction", progress.Fraction);
        WriteNullable(writer, "message", Masked(masker, progress.Message));
        writer.WriteNumber("attempt", progress.Attempt);
        writer.WriteString("reportedAt", progress.ReportedAt.ToUniversalTime());
        writer.WriteEndObject();
    }

    private static void WriteLog(Utf8JsonWriter writer, JobLog log, SensitiveValueMasker? masker)
    {
        writer.WriteStartObject("log");
        writer.WriteStartArray("lines");
        foreach (var line in log.Lines)
        {
            writer.WriteStartObject();
            writer.WriteString("at", line.At.ToUniversalTime());
            writer.WriteString("level", LogLevelText.ToText(line.Level));
            writer.WriteString("category", line.Category);
            writer.WriteString("message", Masked(masker, line.Message));
            writer.WriteStartArray("properties");
            foreach (var (key, value) in line.Properties)
            {
                writer.WriteStartObject();
                writer.WriteString("key", key);
                WriteNullable(writer, "value", Masked(masker, value));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            WriteNullable(writer, "exception", Masked(masker, line.Exception));
            writer.WriteNumber("attempt", line.Attempt);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteBoolean("truncated", log.Truncated);
        writer.WriteEndObject();
    }

    [return: NotNullIfNotNull(nameof(text))]
    private static string? Masked(SensitiveValueMasker? masker, string? text) => masker is null ? text : masker.Mask(text);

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
}
