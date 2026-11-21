using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Bellhop.Http;

/// <summary>
/// Turns off the redirects a primary handler follows itself, on the registrations opted in for HTTP jobs, so Bellhop
/// alone follows redirects, under MaxRedirects and only to the same host. IHttpClientFactory's default primary handler
/// follows them, so a plain AddHttpClient(name) registration would otherwise bypass both rules.
/// </summary>
/// <remarks>
/// It runs after the rest of the handler configuration, the application's included, whatever the order of the calls.
/// A primary handler other than SocketsHttpHandler or HttpClientHandler is trusted not to follow redirects. A
/// SocketsHttpHandler without a ConnectCallback also gets <see cref="DestinationGuard.ConnectAsync"/>, so the connection
/// of an HTTP job or a webhook channel reaches only an address the outbound rules checked; one with the application's
/// own callback keeps it.
/// </remarks>
internal sealed class HttpJobClientFilter(IOptions<HttpJobClients> clients, DestinationGuard guard) : IHttpMessageHandlerBuilderFilter
{
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return builder =>
        {
            next(builder);
            if (builder.Name is not { } name || !clients.Value.Names.Contains(name))
            {
                return;
            }

            // Only when it is on: either handler refuses any setter, an unchanged value included, once it has sent a
            // request, so writing again would break a registration that hands out one shared handler instance.
            switch (builder.PrimaryHandler)
            {
                case SocketsHttpHandler { AllowAutoRedirect: true } sockets:
                    sockets.AllowAutoRedirect = false;
                    break;
                case HttpClientHandler { AllowAutoRedirect: true } client:
                    client.AllowAutoRedirect = false;
                    break;
            }

            InstallConnectGuard(builder.PrimaryHandler);
        };
    }

    // Only on a handler without one, for the reason redirects are written only when on; a shared instance that already
    // has the guard keeps it.
    private void InstallConnectGuard(HttpMessageHandler primary)
    {
        if (primary is SocketsHttpHandler { ConnectCallback: null } sockets)
        {
            sockets.ConnectCallback = guard.ConnectAsync;
        }
    }
}
