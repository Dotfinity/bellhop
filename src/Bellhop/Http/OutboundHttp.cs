using System.Net;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Options;

namespace Bellhop.Http;

/// <summary>
/// Sends Bellhop's own outbound requests, an HTTP job's and a webhook channel's, through a named HttpClient registration
/// under the outbound rules: before every hop the registration's own hosts and <see cref="DestinationGuard.CheckAsync"/>,
/// at connect time <see cref="DestinationGuard.ConnectAsync"/>, for which every request is marked, and redirects followed
/// only to the same scheme, host and port, at most MaxRedirects of them.
/// </summary>
/// <remarks>
/// The registration's HttpClient timeout is turned off: the caller's token bounds the whole exchange, redirects included.
/// Refusals are thrown, never logged here, so each caller logs them with its own context. Thread-safe.
/// </remarks>
internal sealed class OutboundHttp(
    IHttpClientFactory clientFactory,
    IOptions<HttpJobClients> clients,
    DestinationGuard guard,
    IOptions<BellhopOptions> options)
{
    /// <summary>
    /// Sends the request <paramref name="createRequest"/> builds for each hop, following the redirects Bellhop may follow,
    /// and gives the last response to <paramref name="readResponse"/> while the client and the response are still open.
    /// </summary>
    /// <param name="clientName">The registration, opted in with <c>UseForBellhopHttpJobs</c>.</param>
    /// <param name="method">The first hop's method.</param>
    /// <param name="url">The first hop's URL, absolute.</param>
    /// <param name="sendsBody">Whether the first hop sends the body; a redirect may drop it.</param>
    /// <param name="keepsRequest">
    /// Whether a redirect is followed only when it repeats the request as it was (307, 308, or a 301 or 302 of a method
    /// other than POST); a redirect that would rewrite it into a body-less GET is then the answer.
    /// </param>
    /// <param name="createRequest">Builds a hop's request from its method, URL and whether it sends the body.</param>
    /// <param name="readResponse">Reads the response that is the answer.</param>
    /// <param name="ct">Cancels the exchange.</param>
    /// <returns>What <paramref name="readResponse"/> returned.</returns>
    /// <exception cref="OutboundRequestRefusedException">
    /// The rules refused a hop, before it was sent or when its connection was made; the hops before it were sent.
    /// </exception>
    /// <exception cref="HttpRequestException">A hop failed, or a host covered by a wildcard entry could not be resolved.</exception>
    public async Task<T> SendAsync<T>(
        string clientName,
        HttpMethod method,
        Uri url,
        bool sendsBody,
        bool keepsRequest,
        Func<HttpMethod, Uri, bool, HttpRequestMessage> createRequest,
        Func<HttpResponseMessage, CancellationToken, Task<T>> readResponse,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(createRequest);
        ArgumentNullException.ThrowIfNull(readResponse);
        using var client = clientFactory.CreateClient(clientName);

        // The caller's token covers the whole exchange; the client's own timeout would cut it short at its 100-second default.
        client.Timeout = Timeout.InfiniteTimeSpan;

        var maxRedirects = options.Value.MaxRedirects;
        for (var redirects = 0; ; redirects++)
        {
            // The registration's own hosts first, as they need no resolution; the allowlist must permit the host too.
            if ((clients.Value.Check(clientName, url) ?? await guard.CheckAsync(url, ct).ConfigureAwait(false)) is { } refusal)
            {
                throw refusal.ToException();
            }

            using var request = createRequest(method, url, sendsBody);
            request.Options.Set(DestinationGuard.OutboundRequest, true);
            using var response = await SendGuardedAsync(client, request, ct).ConfigureAwait(false);
            if (redirects < maxRedirects && FindRedirect(url, response) is { } next)
            {
                var (nextMethod, nextSendsBody) = Redirected(response.StatusCode, method, sendsBody);
                if (!keepsRequest || (nextMethod == method && nextSendsBody == sendsBody))
                {
                    (method, sendsBody, url) = (nextMethod, nextSendsBody, next);
                    continue;
                }
            }

            return await readResponse(response, ct).ConfigureAwait(false);
        }
    }

    // The guard that checks the connection refuses inside the handler, which wraps its refusal: unwrapped, the caller
    // sees it as a refusal before the request, never as a timeout or a transport failure.
    private static async Task<HttpResponseMessage> SendGuardedAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (FindRefusal(exception.InnerException) is { Rule: not null, Host: not null } refused)
        {
            ExceptionDispatchInfo.Throw(refused);
            throw;
        }
    }

    private static OutboundRequestRefusedException? FindRefusal(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is OutboundRequestRefusedException refused)
            {
                return refused;
            }
        }

        return null;
    }

    /// <summary>
    /// Where a redirect response sends the request, when Bellhop may follow it: a 301, 302, 303, 307 or 308 with a
    /// Location on the same scheme, host and port, without user information. Null makes the response the answer.
    /// </summary>
    private static Uri? FindRedirect(Uri current, HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            || response.Headers.Location is not { } location)
        {
            return null;
        }

        if (!Uri.TryCreate(current, location, out var target) || !target.IsAbsoluteUri || target.UserInfo.Length > 0)
        {
            return null;
        }

        var sameHost = string.Equals(target.Scheme, current.Scheme, StringComparison.Ordinal)
            && target.Port == current.Port
            && string.Equals(OutboundAllowlist.Canonical(target, out _), OutboundAllowlist.Canonical(current, out _), StringComparison.Ordinal);
        return sameHost ? target : null;
    }

    // As browsers and HttpClient do: 303, and 301 or 302 after a POST, continue as a body-less GET; 307 and 308 repeat
    // the request as it was.
    private static (HttpMethod Method, bool SendsBody) Redirected(HttpStatusCode status, HttpMethod method, bool sendsBody) => status switch
    {
        HttpStatusCode.SeeOther when method != HttpMethod.Head => (HttpMethod.Get, false),
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found when method == HttpMethod.Post => (HttpMethod.Get, false),
        _ => (method, sendsBody),
    };
}
