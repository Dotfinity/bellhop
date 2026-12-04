using System.Collections.Immutable;
using Microsoft.AspNetCore.WebUtilities;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The query string of a JSON API read, where the request's text is first checked. A problem names the parameter and
/// why, and never quotes what was sent.
/// </summary>
internal static class DashboardQuery
{
    /// <summary>
    /// Reads the query string into its values. Parameter names are compared ordinally; each is given at most once; an
    /// empty value is taken as not given.
    /// </summary>
    /// <param name="queryString">The request's query string, with or without its leading '?'.</param>
    /// <param name="parameters">Every parameter the read takes, as the OpenAPI document names them.</param>
    /// <param name="read">The read, as a problem names it, such as "the jobs list".</param>
    /// <param name="values">Each parameter given with a value, by its name.</param>
    /// <returns>Why the query string is refused; null when it is not.</returns>
    public static string? FindProblem(
        string? queryString, ImmutableArray<string> parameters, string read, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in new QueryStringEnumerable(queryString))
        {
            var name = pair.DecodeName().ToString();
            if (!parameters.Contains(name, StringComparer.Ordinal))
            {
                return $"The query has a parameter {read} does not take; it takes only {string.Join(", ", parameters)}.";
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
}
