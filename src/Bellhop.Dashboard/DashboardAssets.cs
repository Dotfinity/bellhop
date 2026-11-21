using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Bellhop.Dashboard;

/// <summary>
/// The front end's built files, embedded in the package (TECH-91) and served under the dashboard path with no static-file
/// set-up of the host's own. Each file is its own literal route, so no request path can name anything else.
/// </summary>
internal static class DashboardAssets
{
    /// <summary>The prefix of the embedded resources; the rest of a resource's name is its path under the dashboard.</summary>
    public const string ResourcePrefix = "Bellhop.Dashboard.ui/";

    public const string PagePath = "index.html";

    // The page and its scripts come only from the dashboard itself. The host's own policy, if any, applies as well.
    private const string PagePolicy = "default-src 'self'; base-uri 'none'; object-src 'none'; form-action 'self'; frame-ancestors 'self'";

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.Ordinal)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".svg"] = "image/svg+xml",
    };

    private static readonly Lazy<IReadOnlyList<Asset>> Embedded = new(Load);

    /// <summary>Every embedded file, by its path under the dashboard, such as <c>assets/app.js</c>.</summary>
    public static IReadOnlyList<Asset> All => Embedded.Value;

    public static void Map(DashboardEndpointDataSource endpoints)
    {
        foreach (var asset in All)
        {
            if (asset.Path == PagePath)
            {
                // The page is served at the dashboard path itself, with the trailing slash its relative URLs need.
                endpoints.Map(HttpMethods.Get, "/", DashboardPermission.View, context => ServePageAsync(context, asset));
            }
            else
            {
                endpoints.Map(HttpMethods.Get, "/" + asset.Path, DashboardPermission.View, context => ServeAsync(context, asset));
            }
        }
    }

    private static Task ServePageAsync(HttpContext context, Asset page)
    {
        var path = (context.Request.PathBase + context.Request.Path).Value ?? string.Empty;
        if (path.Length > 0 && !path.EndsWith('/'))
        {
            // Relative to the request, so it holds whatever path base or proxy prefix is in front (NFR-47): the
            // page's relative asset and API URLs resolve under the dashboard only with the slash.
            var segment = path[(path.LastIndexOf('/') + 1)..];
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = Uri.EscapeDataString(segment) + "/" + context.Request.QueryString;
            return Task.CompletedTask;
        }

        var headers = context.Response.Headers;
        headers[HeaderNames.ContentSecurityPolicy] = PagePolicy;
        headers[HeaderNames.XFrameOptions] = "SAMEORIGIN";
        headers["Referrer-Policy"] = "no-referrer";
        return ServeAsync(context, page);
    }

    private static async Task ServeAsync(HttpContext context, Asset asset)
    {
        var response = context.Response;
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        // Revalidated on every load, so a new package version is never mixed with an old cached file; private,
        // because only a request with view permission may have it.
        response.Headers.CacheControl = "private, no-cache";
        response.Headers.ETag = asset.ETag;

        if (context.Request.GetTypedHeaders().IfNoneMatch.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || tag.Tag == asset.ETag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = asset.ContentType;
        response.ContentLength = asset.Content.Length;
        await response.Body.WriteAsync(asset.Content, context.RequestAborted).ConfigureAwait(false);
    }

    private static List<Asset> Load()
    {
        var assembly = typeof(DashboardAssets).Assembly;
        var assets = new List<Asset>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var path = name[ResourcePrefix.Length..];
            if (!ContentTypes.TryGetValue(System.IO.Path.GetExtension(path), out var contentType))
            {
                throw new InvalidOperationException($"The dashboard package embeds {path}, a kind of file it does not serve; the build is broken.");
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var content = copy.ToArray();
            assets.Add(new Asset(path, contentType, content, $"\"{Convert.ToHexStringLower(SHA256.HashData(content))[..32]}\""));
        }

        if (!assets.Any(a => a.Path == PagePath))
        {
            throw new InvalidOperationException($"The dashboard package embeds no {PagePath}; the build is broken.");
        }

        return assets;
    }

    internal sealed record Asset(string Path, string ContentType, byte[] Content, string ETag);
}
