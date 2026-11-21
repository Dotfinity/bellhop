using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.AspNetCore.WebUtilities;

namespace Bellhop.Dashboard;

/// <summary>
/// A request for a page of the jobs list, read from the query string of <c>GET {path}/api/jobs</c>, which is where
/// the request's text is checked. A problem names the parameter and why, and never quotes what was sent.
/// </summary>
internal sealed record JobListRequest(JobQuery Query, JobId? After, int Limit)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;

    /// <summary>Every query parameter the jobs list takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> Parameters =
        ["state", "name", "queue", "tag", "correlationId", "parent", "from", "before", "after", "limit"];

    // A time must say its offset: one without would be read in the server's time zone, which the caller cannot see.
    private static readonly ImmutableArray<string> OffsetTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mmzzz",
    ];

    private static readonly ImmutableArray<string> UtcTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm'Z'",
    ];

    /// <summary>
    /// Reads the query string. Parameter names are compared ordinally; each is given at most once; an empty value is
    /// taken as not given.
    /// </summary>
    /// <param name="queryString">The request's query string, with or without its leading '?'.</param>
    /// <param name="jobs">The job types this node registered, whose aliases a name filter matches too.</param>
    /// <param name="request">The request, when the query string is valid.</param>
    /// <param name="problem">Why the query string is refused, when it is not valid.</param>
    public static bool TryParse(
        string? queryString,
        JobRegistry jobs,
        [NotNullWhen(true)] out JobListRequest? request,
        [NotNullWhen(false)] out string? problem)
    {
        request = null;
        problem = FindReadProblem(queryString, out var values) ?? FindBuildProblem(values, jobs, out request);
        return problem is null;
    }

    private static string? FindReadProblem(string? queryString, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in new QueryStringEnumerable(queryString))
        {
            var name = pair.DecodeName().ToString();
            if (!Parameters.Contains(name, StringComparer.Ordinal))
            {
                return $"The query has a parameter the jobs list does not take; it takes only {string.Join(", ", Parameters)}.";
            }

            if (!given.Add(name))
            {
                return $"The query parameter {name} is given more than once; give it at most once.";
            }

            var value = pair.DecodeValue().ToString();
            if (value.Length > 0)
            {
                values[name] = value;
            }
        }

        return null;
    }

    private static string? FindBuildProblem(Dictionary<string, string> values, JobRegistry jobs, out JobListRequest? request)
    {
        request = null;
        JobState? state = null;
        if (values.TryGetValue("state", out var stateText))
        {
            if (!JobStateText.TryParse(stateText, out var parsed))
            {
                return "The query parameter state is not a job state; it is one of scheduled, enqueued, processing, " +
                    "succeeded, failed, deadLettered, cancelled, awaiting or unroutable.";
            }

            state = parsed;
        }

        string[]? names = null;
        if (values.TryGetValue("name", out var name))
        {
            if (NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } nameProblem)
            {
                return $"The query parameter name is not a job name a store keeps. {nameProblem}";
            }

            names = NamesOf(name, jobs);
        }

        var queue = values.GetValueOrDefault("queue");
        if (queue is not null && NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } queueProblem)
        {
            return $"The query parameter queue is not a queue name a store keeps. {queueProblem}";
        }

        var tag = values.GetValueOrDefault("tag");
        var correlationId = values.GetValueOrDefault("correlationId");
        if ((FindIndexValueProblem("tag", tag) ?? FindIndexValueProblem("correlationId", correlationId)) is { } indexProblem)
        {
            return indexProblem;
        }

        if (FindIdProblem(values, "parent", out var parent) is { } parentProblem)
        {
            return parentProblem;
        }

        if (FindIdProblem(values, "after", out var after) is { } afterProblem)
        {
            return afterProblem;
        }

        if (FindTimeProblem(values, "from", out var from) is { } fromProblem)
        {
            return fromProblem;
        }

        if (FindTimeProblem(values, "before", out var before) is { } beforeProblem)
        {
            return beforeProblem;
        }

        if (from >= before)
        {
            return "The query parameter from is not earlier than before, so no job could match.";
        }

        var limit = DefaultLimit;
        if (values.TryGetValue("limit", out var limitText)
            && !(int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit is >= 1 and <= MaxLimit))
        {
            return $"The query parameter limit is not a whole number from 1 to {MaxLimit}.";
        }

        request = new JobListRequest(new JobQuery(state, names, queue, tag, correlationId, parent, from, before), after, limit);
        return null;
    }

    // A registered job is stored under its name or any of its aliases, so a filter by one finds the jobs stored under each.
    private static string[] NamesOf(string name, JobRegistry jobs) =>
        jobs.TryResolve(name, out var registration)
            ? registration.StoredNames.Where(n => NewJob.FindIdentifierProblem(n, NewJob.MaxNameLength) is null).ToArray()
            : [name];

    private static string? FindIndexValueProblem(string parameter, string? value) =>
        value is not null && StoreText.FindProblem(value, IJobIndex.MaxValueLength, allowBlank: true) is { } problem
            ? $"The query parameter {parameter} is not a value the index keeps. {problem}"
            : null;

    private static string? FindIdProblem(Dictionary<string, string> values, string parameter, out JobId? id)
    {
        id = null;
        return values.TryGetValue(parameter, out var text) && !JobId.TryCreate(text, out id)
            ? $"The query parameter {parameter} is not a job id: ids are 1 to {JobId.MaxLength} characters of a-z, 0-9, '-' and '_'."
            : null;
    }

    private static string? FindTimeProblem(Dictionary<string, string> values, string parameter, out DateTimeOffset? at)
    {
        at = null;
        if (!values.TryGetValue(parameter, out var text))
        {
            return null;
        }

        if (TryParseTime(text, OffsetTimeFormats, DateTimeStyles.None, out var parsed)
            || TryParseTime(text, UtcTimeFormats, DateTimeStyles.AssumeUniversal, out parsed))
        {
            at = parsed;
            return null;
        }

        return $"The query parameter {parameter} is not an ISO 8601 date and time with its offset or Z, such as 2026-11-21T09:50:00Z; a + in an offset is sent as %2B, such as 2026-11-21T10:50:00%2B01:00.";
    }

    private static bool TryParseTime(string text, ImmutableArray<string> formats, DateTimeStyles styles, out DateTimeOffset parsed)
    {
        foreach (var format in formats)
        {
            if (DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, styles, out parsed))
            {
                return true;
            }
        }

        parsed = default;
        return false;
    }
}
