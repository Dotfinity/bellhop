using System.Text.Json;
using Bellhop.Dashboard.JobLinks;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Views;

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
    /// A job's detail, its free texts shown as <paramref name="texts"/> says, with its <paramref name="link"/>; with its
    /// captured log unless <paramref name="withLog"/> is false, as the job's stream sends the log in events of its own.
    /// The view's children may hold one more than <paramref name="maxChildren"/>, which only says more follow.
    /// </summary>
    public static void WriteDetail(Utf8JsonWriter writer, JobView view, int maxChildren, JobMasking texts, ShownJobLink? link, bool withLog)
    {
        var (job, history, log, children, parent, batch) = view;
        writer.WriteStartObject();
        WriteSummaryProperties(writer, Summarize(job));
        writer.WriteBoolean("cancellationRequested", job.CancellationRequested);

        // A string, never raw JSON, so a payload that is not valid JSON cannot break the response.
        writer.WriteString("payload", texts.Payload);

        writer.WriteStartArray("parameters");
        foreach (var parameter in job.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("key", parameter.Key);
            writer.WriteString("value", texts.Show(parameter.Value));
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
            WriteAttempt(writer, attempt, texts);
        }

        writer.WriteEndArray();
        WriteProgress(writer, job.Progress, texts);
        if (withLog)
        {
            writer.WriteStartObject("log");
            WriteLogLines(writer, log, 0, texts);
            writer.WriteEndObject();
        }

        writer.WriteStartArray("children");
        for (var i = 0; i < Math.Min(children.Count, maxChildren); i++)
        {
            WriteSummary(writer, children[i]);
        }

        writer.WriteEndArray();
        writer.WriteBoolean("moreChildren", children.Count > maxChildren);
        WriteRelations(writer, job, parent, batch, texts);
        if (link is null)
        {
            writer.WriteNull("link");
        }
        else
        {
            writer.WriteStartObject("link");
            writer.WriteString("text", link.Text);
            writer.WriteString("url", link.Url);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    // The parent is written as the jobs list writes a job, so its progress shows only as the fraction there too.
    private static void WriteRelations(Utf8JsonWriter writer, JobInfo job, JobInfo? parent, BatchInfo? batch, JobMasking texts)
    {
        WriteNullable(writer, "continuationCondition", job.ContinuationCondition is { } condition ? ContinuationConditionText.ToText(condition) : null);
        writer.WritePropertyName("parent");
        if (parent is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            WriteSummary(writer, Summarize(parent));
        }

        WriteNullable(writer, "batchId", job.BatchId);
        if (batch is null)
        {
            writer.WriteNull("batch");
            return;
        }

        writer.WriteStartObject("batch");
        writer.WriteString("id", batch.Id);
        // The application names a batch, and may name it after a member's values.
        writer.WriteString("name", texts.Show(batch.Name));
        writer.WriteString("state", BatchStateText.ToText(batch.State));
        writer.WriteNumber("memberCount", batch.MemberCount);
        writer.WriteEndObject();
    }

    /// <summary>
    /// A job in a list. Its progress is only the fraction: a list reads no payload, so it cannot mask the message, which
    /// the job's detail shows.
    /// </summary>
    private static void WriteSummary(Utf8JsonWriter writer, JobSummary job)
    {
        writer.WriteStartObject();
        WriteSummaryProperties(writer, job);
        if (job.Progress is { } progress)
        {
            writer.WriteStartObject("progress");
            writer.WriteNumber("fraction", CheckedFraction(progress));
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("progress");
        }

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
        Progress = job.Progress,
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

    private static void WriteAttempt(Utf8JsonWriter writer, JobAttempt attempt, JobMasking texts)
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
            writer.WriteString("message", texts.Show(failure.Message));
            writer.WriteString("stackTrace", texts.Show(failure.StackTrace));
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

    private static void WriteProgress(Utf8JsonWriter writer, JobProgress? progress, JobMasking texts)
    {
        if (progress is null)
        {
            writer.WriteNull("progress");
            return;
        }

        writer.WriteStartObject("progress");
        writer.WriteNumber("fraction", CheckedFraction(progress));
        WriteNullable(writer, "message", texts.Show(progress.Message));
        writer.WriteNumber("attempt", progress.Attempt);
        writer.WriteString("reportedAt", progress.ReportedAt.ToUniversalTime());
        writer.WriteEndObject();
    }

    // A store that holds a fraction no report can make answers like any value this dashboard does not know.
    private static double CheckedFraction(JobProgress progress) =>
        double.IsFinite(progress.Fraction) && progress.Fraction is >= 0 and <= 1
            ? progress.Fraction
            : throw new ArgumentOutOfRangeException(nameof(progress), progress.Fraction, "The progress is not a fraction from 0 to 1.");

    /// <summary>
    /// The lines of <paramref name="log"/> from the one numbered <paramref name="from"/>, as the job's stream sends them
    /// in a log event, with whether the log was cut.
    /// </summary>
    public static void WriteLogUpdate(Utf8JsonWriter writer, JobLog log, int from, JobMasking texts)
    {
        writer.WriteStartObject();
        writer.WriteNumber("from", from);
        WriteLogLines(writer, log, from, texts);
        writer.WriteEndObject();
    }

    private static void WriteLogLines(Utf8JsonWriter writer, JobLog log, int from, JobMasking texts)
    {
        writer.WriteStartArray("lines");
        for (var i = from; i < log.Lines.Count; i++)
        {
            var line = log.Lines[i];
            writer.WriteStartObject();
            writer.WriteString("at", line.At.ToUniversalTime());
            writer.WriteString("level", LogLevelText.ToText(line.Level));
            writer.WriteString("category", line.Category);
            writer.WriteString("message", texts.Show(line.Message));
            writer.WriteStartArray("properties");
            foreach (var (key, value) in line.Properties)
            {
                writer.WriteStartObject();
                writer.WriteString("key", key);
                WriteNullable(writer, "value", texts.Show(value));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            WriteNullable(writer, "exception", texts.Show(line.Exception));
            writer.WriteNumber("attempt", line.Attempt);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteBoolean("truncated", log.Truncated);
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
