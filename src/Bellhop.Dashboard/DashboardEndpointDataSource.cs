using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Bellhop.Dashboard;

/// <summary>
/// The dashboard's endpoints. Each is classified by the permission it needs and wrapped in the access check after
/// every convention has run, so no endpoint can be mapped without one. The dashboard owns its data source, rather than
/// a route group, so its endpoints are built once and the node's start sees exactly what the host will serve.
/// </summary>
internal sealed class DashboardEndpointDataSource(string path, Func<EndpointProtection, RequestDelegate, DashboardPermission, RequestDelegate> guard)
    : EndpointDataSource
{
    private readonly List<Route> _routes = [];
    private readonly List<Action<EndpointBuilder>> _conventions = [];
    private readonly List<Action<EndpointBuilder>> _finallyConventions = [];
    private readonly Lock _lock = new();
    private IReadOnlyList<Endpoint>? _endpoints;

    public override IReadOnlyList<Endpoint> Endpoints
    {
        get
        {
            lock (_lock)
            {
                return _endpoints ??= _routes.Select(Build).ToList();
            }
        }
    }

    public override IChangeToken GetChangeToken() => NullChangeToken.Singleton;

    /// <summary>Maps an endpoint under the dashboard path, such as <c>/api/access</c>, needing the given permission.</summary>
    public void Map(string method, string route, DashboardPermission needs, RequestDelegate handler)
    {
        if (needs == DashboardPermission.None)
        {
            throw new ArgumentException("A dashboard endpoint needs view or operate.", nameof(needs));
        }

        Change(() => _routes.Add(new Route(method, route, needs, handler)));
    }

    public void AddConvention(Action<EndpointBuilder> convention) => Change(() => _conventions.Add(convention));

    public void AddFinallyConvention(Action<EndpointBuilder> convention) => Change(() => _finallyConventions.Add(convention));

    private void Change(Action change)
    {
        lock (_lock)
        {
            if (_endpoints is not null)
            {
                throw new InvalidOperationException(
                    $"The Bellhop dashboard at {DashboardPath.Display(path)} is already in use; configure it before the host starts.");
            }

            change();
        }
    }

    private RouteEndpoint Build(Route route)
    {
        var builder = new RouteEndpointBuilder(route.Handler, RoutePatternFactory.Parse(path + route.Pattern), order: 0)
        {
            DisplayName = $"Bellhop dashboard {route.Method} {path}{route.Pattern}",
        };
        builder.Metadata.Add(new HttpMethodMetadata([route.Method]));
        builder.Metadata.Add(new ExcludeFromDescriptionAttribute());
        builder.Metadata.Add(new DashboardEndpointNeeds(route.Needs));

        foreach (var convention in _conventions)
        {
            convention(builder);
        }

        foreach (var convention in _finallyConventions)
        {
            convention(builder);
        }

        // Last, so the check sees the metadata every convention added and wraps whatever handler they left.
        var protection = EndpointProtection.From(builder.Metadata);
        builder.Metadata.Add(protection);
        var handler = builder.RequestDelegate ?? throw new InvalidOperationException(
            $"A convention removed the handler of {builder.DisplayName}.");
        builder.RequestDelegate = guard(protection, handler, route.Needs);
        return (RouteEndpoint)builder.Build();
    }

    private sealed record Route(string Method, string Pattern, DashboardPermission Needs, RequestDelegate Handler);
}

/// <summary>The permission a dashboard endpoint needs: view for pages and reads, operate for actions.</summary>
internal sealed record DashboardEndpointNeeds(DashboardPermission Permission);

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
