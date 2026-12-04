using Microsoft.AspNetCore.Routing.Patterns;

namespace Bellhop.Dashboard.Endpoints;

internal static class DashboardPath
{
    /// <summary>The dashboard's path as a route prefix: a literal path starting with a slash, with no trailing slash ("" for the root).</summary>
    /// <exception cref="ArgumentException">The pattern is blank, does not start with a slash, or has route parameters.</exception>
    public static string Normalize(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (!pattern.StartsWith('/'))
        {
            throw new ArgumentException($"The dashboard path \"{pattern}\" must start with a slash, such as \"/jobs\".", nameof(pattern));
        }

        RoutePattern parsed;
        try
        {
            parsed = RoutePatternFactory.Parse(pattern);
        }
        catch (RoutePatternException exception)
        {
            throw new ArgumentException($"The dashboard path \"{pattern}\" is not a valid route: {exception.Message}", nameof(pattern), exception);
        }

        if (parsed.Parameters.Count > 0)
        {
            throw new ArgumentException(
                $"The dashboard path \"{pattern}\" has route parameters; it must be a literal path, such as \"/jobs\".", nameof(pattern));
        }

        return pattern.TrimEnd('/');
    }

    public static string Display(string path) => path.Length == 0 ? "/" : path;
}
