using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A reverse proxy for the browser tests: Kestrel on another port of 127.0.0.1 that forwards each request to the host
/// with HttpClient, the path rewritten as the set-up's proxy does and with its headers added, and a request's body with
/// its content headers. It streams responses, flushing after every read, so a Server-Sent Events stream flows through
/// as a non-buffering proxy passes it.
/// </summary>
internal sealed class ReverseProxy : IAsyncDisposable
{
    // Hop-by-hop headers, which a proxy does not forward (RFC 9110 section 7.6.1), and the ones it sets itself.
    private static readonly HashSet<string> _notForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host",
    };

    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private ReverseProxy(WebApplication app, HttpClient client, Uri address)
    {
        _app = app;
        _client = client;
        Address = address;
    }

    public Uri Address { get; }

    /// <summary>
    /// Starts a proxy to <paramref name="upstream"/>. <paramref name="rewrite"/> gives the upstream path of a request's
    /// path, or null for a path the proxy does not serve; <paramref name="addHeaders"/> adds the proxy's own headers.
    /// </summary>
    public static async Task<ReverseProxy> StartAsync(Uri upstream, Func<string, string?> rewrite, Action<HttpContext, HttpRequestMessage> addHeaders)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        app.Run(context => ForwardAsync(context, client, upstream, rewrite, addHeaders));
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new ReverseProxy(app, client, new Uri(address.TrimEnd('/') + "/"));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _client.Dispose();
    }

    private static async Task ForwardAsync(
        HttpContext context, HttpClient client, Uri upstream, Func<string, string?> rewrite, Action<HttpContext, HttpRequestMessage> addHeaders)
    {
        if (rewrite(context.Request.Path.Value ?? "/") is not { } path)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), new Uri(upstream, path + context.Request.QueryString));
        if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
        {
            request.Content = new StreamContent(context.Request.Body);
        }

        foreach (var header in context.Request.Headers.Where(h => !_notForwarded.Contains(h.Key)))
        {
            // Content-Type and Content-Length belong to the body, which HttpClient keeps apart from the request's headers.
            if (!request.Headers.TryAddWithoutValidation(header.Key, (IEnumerable<string?>)header.Value))
            {
                request.Content?.Headers.TryAddWithoutValidation(header.Key, (IEnumerable<string?>)header.Value);
            }
        }

        addHeaders(context, request);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers).Where(h => !_notForwarded.Contains(h.Key)))
            {
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }

            await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
        catch (Exception exception) when (context.RequestAborted.IsCancellationRequested && exception is OperationCanceledException or IOException or HttpRequestException)
        {
            // The browser went: the forwarded request is cancelled with it, which ends the host's stream too.
        }
    }
}
