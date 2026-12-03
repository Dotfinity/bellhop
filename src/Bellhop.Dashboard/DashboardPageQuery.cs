using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.WebUtilities;

namespace Bellhop.Dashboard;

/// <summary>
/// The query string of a list read a page at a time, whose only parameter is where the page starts. A problem names the
/// parameter and why, and never quotes what was sent.
/// </summary>
internal static class DashboardPageQuery
{
    /// <summary>Every query parameter such a list takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> Parameters = ["after"];

    /// <summary>
    /// Reads the query string. The parameter's name is compared ordinally and it is given at most once; an empty value is
    /// taken as not given.
    /// </summary>
    /// <param name="queryString">The request's query string, with or without its leading '?'.</param>
    /// <param name="list">The list's name, for the problem, such as "the tags list".</param>
    /// <param name="after">The value of after; null when it is not given.</param>
    /// <param name="problem">Why the query string is refused, when it is not valid.</param>
    public static bool TryRead(string? queryString, string list, out string? after, [NotNullWhen(false)] out string? problem)
    {
        after = null;
        var given = false;
        foreach (var pair in new QueryStringEnumerable(queryString))
        {
            var name = pair.DecodeName().ToString();
            if (!Parameters.Contains(name, StringComparer.Ordinal))
            {
                problem = $"The query has a parameter {list} does not take; it takes only {string.Join(", ", Parameters)}.";
                return false;
            }

            if (given)
            {
                problem = $"The query parameter {name} is given more than once; give it at most once.";
                return false;
            }

            given = true;
            var value = pair.DecodeValue().ToString();
            after = value.Length > 0 ? value : null;
        }

        problem = null;
        return true;
    }
}
