using System.Collections.Immutable;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>The query of a keyset-paged list: after, the key of the last item of the page before.</summary>
internal static class DashboardPaging
{
    /// <summary>Reads the list's query string and checks its after as a key of the list.</summary>
    /// <param name="queryString">The request's query string, with or without its leading '?'.</param>
    /// <param name="parameters">Every parameter the list takes, as the OpenAPI document names them.</param>
    /// <param name="list">The list, as a problem names it, such as "the queues list".</param>
    /// <param name="key">What after must be, as a problem names it, such as "a queue name".</param>
    /// <param name="findKeyProblem">Why a value is not such a key; null when it is.</param>
    /// <param name="after">The after given; null when none is.</param>
    /// <returns>Why the query string is refused; null when it is not.</returns>
    public static string? FindAfterProblem(
        string? queryString,
        ImmutableArray<string> parameters,
        string list,
        string key,
        Func<string, string?> findKeyProblem,
        out string? after)
    {
        after = null;
        if (DashboardQuery.FindProblem(queryString, parameters, list, out var values) is { } problem)
        {
            return problem;
        }

        after = values.GetValueOrDefault("after");
        return after is not null && findKeyProblem(after) is { } afterProblem
            ? $"The query parameter after is not {key}. {afterProblem}"
            : null;
    }
}
