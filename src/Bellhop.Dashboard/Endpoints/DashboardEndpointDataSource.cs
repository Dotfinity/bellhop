using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Bellhop.Dashboard.Endpoints;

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
    private bool _skipsHostAuthorization;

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

        // A GET can be sent by a link, an image or a prefetch from any page, so a state change is never one.
        if (needs == DashboardPermission.Operate && (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)))
        {
            throw new ArgumentException("An operate endpoint changes state, so it is never mapped on GET or HEAD.", nameof(method));
        }

        Change(() => _routes.Add(new Route(method, route, needs, handler)));
    }

    public void AddConvention(Action<EndpointBuilder> convention) => Change(() => _conventions.Add(convention));

    public void AddFinallyConvention(Action<EndpointBuilder> convention) => Change(() => _finallyConventions.Add(convention));

    /// <summary>Lets every request reach the dashboard's own check past the host's authorization middleware.</summary>
    public void SkipHostAuthorization() => Change(() => _skipsHostAuthorization = true);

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

        // A script sends no cookie, so the host's middleware would challenge it before its key is judged, and basic
        // authentication is no requirement the middleware knows. The check judges every request itself: by its key, its
        // Basic credentials or the endpoint's requirement, so it stays the only check.
        if (_skipsHostAuthorization)
        {
            builder.Metadata.Add(new OwnCheckAllowAnonymous());
        }

        var handler = builder.RequestDelegate ?? throw new InvalidOperationException(
            $"A convention removed the handler of {builder.DisplayName}.");
        builder.RequestDelegate = guard(protection, handler, route.Needs);
        return (RouteEndpoint)builder.Build();
    }

    private sealed record Route(string Method, string Pattern, DashboardPermission Needs, RequestDelegate Handler);
}
