using System.Collections.Immutable;
using System.Globalization;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Views;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's bulk requeue of dead-lettered jobs, through the registered <see cref="IJobClient"/>, else Bellhop's
/// own. The list itself is the jobs list filtered by state.
/// </summary>
internal sealed class DashboardDeadLetters(DashboardActions actions)
{
    /// <summary>
    /// The most matching jobs one request looks at, so a request ends in reasonable time however many match; a request
    /// that starts after the answer's next goes on with the rest.
    /// </summary>
    public const int MaxJobsPerRequest = 1000;

    private static readonly ImmutableArray<string> _properties = ["name", "queue", "tag", "deadLetteredFrom", "deadLetteredBefore", "after"];

    /// <summary><c>POST {path}/api/dead-letters/requeue</c>.</summary>
    public Task RequeueAsync(HttpContext context) =>
        actions.RunAsync(context, "requeue dead-lettered jobs", _properties, values =>
            FindFilterProblem(values, out var filter, out var after) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(filter, after), async (_, ct) =>
                {
                    // A replaced client has only the unbounded call, which leaves nothing to go on with.
                    var client = actions.Client;
                    var (result, next) = client is JobClient bounded
                        ? await bounded.RequeueDeadLetteredAsync(filter, MaxJobsPerRequest, after, ct).ConfigureAwait(false)
                        : new DeadLetterRequeueBatch(await client.RequeueDeadLetteredAsync(filter, ct).ConfigureAwait(false), Next: null);
                    var logged = string.Create(
                        CultureInfo.InvariantCulture,
                        $"requeued {result.Requeued}, skipped {result.SkippedStateChanged} whose state changed and {result.SkippedKeyHeld} whose unique key is held{(next is null ? string.Empty : $", more remain after job {next}")}");
                    return new DashboardActionResult(logged, writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("requeued", result.Requeued);
                        writer.WriteNumber("skippedStateChanged", result.SkippedStateChanged);
                        writer.WriteNumber("skippedKeyHeld", result.SkippedKeyHeld);
                        writer.WriteBoolean("more", next is not null);
                        if (next is null)
                        {
                            writer.WriteNull("next");
                        }
                        else
                        {
                            writer.WriteString("next", next.Value);
                        }

                        writer.WriteEndObject();
                    });
                }, singleWrite: false));

    private static string? FindFilterProblem(IReadOnlyDictionary<string, string> values, out DeadLetterFilter filter, out JobId? after)
    {
        filter = new DeadLetterFilter();
        after = null;
        if (values.TryGetValue("after", out var afterText) && !JobId.TryCreate(afterText, out after))
        {
            return $"The body's after is not a job id: ids are 1 to {JobId.MaxLength} characters of a-z, 0-9, '-' and '_'.";
        }

        // Where to start is no criterion: it narrows nothing.
        if (values.Keys.All(k => k == "after"))
        {
            return "The body sets no criterion; set at least one of name, queue, tag, deadLetteredFrom or deadLetteredBefore.";
        }

        var name = values.GetValueOrDefault("name");
        if (name is not null && NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } nameProblem)
        {
            return $"The body's name is not a job name a store keeps. {nameProblem}";
        }

        var queue = values.GetValueOrDefault("queue");
        if (queue is not null && NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } queueProblem)
        {
            return $"The body's queue is not a queue name a store keeps. {queueProblem}";
        }

        var tag = values.GetValueOrDefault("tag");
        if (tag is not null && StoreText.FindProblem(tag, IJobIndex.MaxValueLength, allowBlank: true) is { } tagProblem)
        {
            return $"The body's tag is not a value the index keeps. {tagProblem}";
        }

        if (FindTimeProblem(values, "deadLetteredFrom", out var from) is { } fromProblem)
        {
            return fromProblem;
        }

        if (FindTimeProblem(values, "deadLetteredBefore", out var before) is { } beforeProblem)
        {
            return beforeProblem;
        }

        if (from >= before)
        {
            return "The body's deadLetteredFrom is not earlier than its deadLetteredBefore, so no job could match.";
        }

        filter = new DeadLetterFilter { Name = name, Queue = queue, Tag = tag, DeadLetteredFrom = from, DeadLetteredBefore = before };
        return null;
    }

    private static string? FindTimeProblem(IReadOnlyDictionary<string, string> values, string property, out DateTimeOffset? at)
    {
        at = null;
        if (!values.TryGetValue(property, out var text))
        {
            return null;
        }

        if (IsoTimeText.TryParse(text, out var parsed))
        {
            at = parsed;
            return null;
        }

        return $"The body's {property} is not an ISO 8601 date and time with its offset or Z, such as 2026-11-21T09:50:00Z.";
    }

    // The values are checked names, tags and times, never a payload; the tag is escaped, as it may hold control characters.
    private static string Target(DeadLetterFilter filter, JobId? after)
    {
        var criteria = new List<string>();
        if (filter.Name is { } name)
        {
            criteria.Add($"name {DashboardActions.Quote(name)}");
        }

        if (filter.Queue is { } queue)
        {
            criteria.Add($"queue {DashboardActions.Quote(queue)}");
        }

        if (filter.Tag is { } tag)
        {
            criteria.Add($"tag {DashboardActions.Quote(tag)}");
        }

        if (filter.DeadLetteredFrom is { } from)
        {
            criteria.Add(string.Create(CultureInfo.InvariantCulture, $"dead-lettered from {from.ToUniversalTime():O}"));
        }

        if (filter.DeadLetteredBefore is { } before)
        {
            criteria.Add(string.Create(CultureInfo.InvariantCulture, $"dead-lettered before {before.ToUniversalTime():O}"));
        }

        // An id is a-z, 0-9, '-' and '_' only, so it needs no quoting.
        return $"the dead-lettered jobs with {string.Join(", ", criteria)}{(after is null ? string.Empty : $", after job {after}")}";
    }
}
