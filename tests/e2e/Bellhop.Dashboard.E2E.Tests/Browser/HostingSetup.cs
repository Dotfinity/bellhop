using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// One way the dashboard is reached in production, reproduced on loopback: what sits in front of the host, the one thing
/// the host adds for it (the standard forwarded-headers middleware, or the path base the set-up is), and the URL the
/// browser opens the dashboard at. The host's forwarded-headers options keep their defaults for known proxies, which
/// trust loopback, where the stand-in proxies run.
/// </summary>
internal sealed class HostingSetup : IAsyncDisposable
{
    private HostingSetup(BrowserHost host, ReverseProxy? proxy, Uri entry)
    {
        Host = host;
        Proxy = proxy;
        Entry = entry;
    }

    public static IReadOnlyList<string> Names { get; } = ["reverse proxy", "UsePathBase", "IIS virtual directory", "Azure Front Door"];

    public BrowserHost Host { get; }

    public ReverseProxy? Proxy { get; }

    /// <summary>The dashboard's page as the browser opens it, with its trailing slash.</summary>
    public Uri Entry { get; }

    /// <summary>The same without the trailing slash, which the dashboard redirects from.</summary>
    public Uri EntryWithoutSlash => new(Entry.ToString().TrimEnd('/'));

    public static Task<HostingSetup> StartAsync(string name) => name switch
    {
        "reverse proxy" => ReverseProxyAsync(),
        "UsePathBase" => PathBaseAsync(),
        "IIS virtual directory" => IisVirtualDirectoryAsync(),
        "Azure Front Door" => FrontDoorAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No such set-up."),
    };

    public async ValueTask DisposeAsync()
    {
        if (Proxy is not null)
        {
            await Proxy.DisposeAsync();
        }

        await Host.DisposeAsync();
    }

    /// <summary>
    /// A reverse proxy that serves the app under /proxy, strips the prefix and says so in X-Forwarded-Prefix, with
    /// X-Forwarded-For, -Proto and -Host, as nginx or YARP configured for a sub-path does.
    /// </summary>
    private static async Task<HostingSetup> ReverseProxyAsync()
    {
        var host = await BrowserHost.StartAsync(front: app => app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedPrefix,
        }));
        var proxy = await ReverseProxy.StartAsync(
            host.Address,
            path => path == "/proxy" ? "/" : path.StartsWith("/proxy/", StringComparison.Ordinal) ? path["/proxy".Length..] : null,
            (context, request) =>
            {
                request.Headers.Add("X-Forwarded-For", context.Connection.RemoteIpAddress!.ToString());
                request.Headers.Add("X-Forwarded-Proto", context.Request.Scheme);
                request.Headers.Add("X-Forwarded-Host", context.Request.Host.Value);
                request.Headers.Add("X-Forwarded-Prefix", "/proxy");
            });
        return new HostingSetup(host, proxy, new Uri(proxy.Address, "proxy" + host.DashboardPath + "/"));
    }

    /// <summary>The application itself mounted under /base with UsePathBase; the browser reaches the host directly.</summary>
    private static async Task<HostingSetup> PathBaseAsync()
    {
        var host = await BrowserHost.StartAsync(front: app =>
        {
            app.UseForwardedHeaders();
            app.UsePathBase("/base");
        });
        return new HostingSetup(host, null, new Uri(host.Address, "base" + host.DashboardPath + "/"));
    }

    /// <summary>
    /// A stand-in for an IIS site with the app in the virtual directory /vdir, behind the ASP.NET Core Module out of
    /// process. IIS forwards the full path, /vdir included, with X-Original-For and X-Original-Proto; ASP.NET Core's IIS
    /// integration then moves the virtual directory from Path to PathBase and reads those headers. The middleware below
    /// does that move as the integration does, and the forwarded-headers options use the header names it sets.
    /// </summary>
    private static async Task<HostingSetup> IisVirtualDirectoryAsync()
    {
        var host = await BrowserHost.StartAsync(front: app =>
        {
            app.UseForwardedHeaders(new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardedForHeaderName = "X-Original-For",
                ForwardedProtoHeaderName = "X-Original-Proto",
            });
            app.Use((context, next) =>
            {
                // What IIS integration does with the application's virtual path (ASPNETCORE_APPL_PATH).
                if (context.Request.Path.StartsWithSegments("/vdir", StringComparison.OrdinalIgnoreCase, out var rest))
                {
                    context.Request.PathBase = context.Request.PathBase.Add("/vdir");
                    context.Request.Path = rest;
                }

                return next(context);
            });
        });
        var proxy = await ReverseProxy.StartAsync(
            host.Address,
            path => path.StartsWith("/vdir", StringComparison.Ordinal) ? path : null,
            (context, request) =>
            {
                request.Headers.Add("X-Original-For", $"{context.Connection.RemoteIpAddress}:{context.Connection.RemotePort}");
                request.Headers.Add("X-Original-Proto", context.Request.Scheme);
                request.Headers.Add("MS-ASPNETCORE-TOKEN", "iis-stand-in");
            });
        return new HostingSetup(host, proxy, new Uri(proxy.Address, "vdir" + host.DashboardPath + "/"));
    }

    /// <summary>
    /// A stand-in for Azure Front Door in front of an origin whose route has the origin path /app: the browser asks for
    /// /jobs/, the origin receives /app/jobs/, and nothing tells the host about the difference. Front Door's headers say
    /// the browser used https at the Front Door host. The host maps the dashboard at /app/jobs, where its requests land.
    /// </summary>
    private static async Task<HostingSetup> FrontDoorAsync()
    {
        var host = await BrowserHost.StartAsync("/app/jobs", app => app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
        }));
        var proxy = await ReverseProxy.StartAsync(
            host.Address,
            path => "/app" + path,
            (context, request) =>
            {
                var client = context.Connection.RemoteIpAddress!.ToString();
                request.Headers.Add("X-Forwarded-For", client);
                request.Headers.Add("X-Forwarded-Proto", "https");
                request.Headers.Add("X-Forwarded-Host", context.Request.Host.Value);
                request.Headers.Add("X-Azure-FDID", "6f1d3a2b-0c4e-4b8a-9d7f-2e5c8a1b3f90");
                request.Headers.Add("X-Azure-ClientIP", client);
            });
        return new HostingSetup(host, proxy, new Uri(proxy.Address, "jobs/"));
    }
}
