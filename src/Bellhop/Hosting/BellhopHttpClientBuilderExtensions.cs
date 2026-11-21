using Bellhop;
using Bellhop.Http;

#pragma warning disable IDE0130 // In the namespace it extends, so UseForBellhopHttpJobs needs no using.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Opts named HttpClient registrations in for Bellhop's HTTP jobs.</summary>
public static class BellhopHttpClientBuilderExtensions
{
    /// <summary>
    /// Lets HTTP jobs send through this named registration, referenced by its name in
    /// <see cref="HttpRequestJob.ClientName"/>. Put the credentials and other secrets a job needs here, in a delegating
    /// handler or the default request headers, never in the job's payload. Calling it again changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bellhop follows redirects itself, under <see cref="BellhopOptions.MaxRedirects"/> and only to the same host, so it
    /// turns automatic redirects off on this registration's primary handler after the rest of its configuration, when the
    /// handler is a SocketsHttpHandler or an HttpClientHandler. A primary handler of another type must not follow
    /// redirects itself. The registration's HttpClient timeout is not used: each job's own timeout is.
    /// </para>
    /// <para>
    /// When the primary handler is a SocketsHttpHandler (the default one of <c>AddHttpClient(name)</c> is) without a
    /// ConnectCallback, Bellhop sets one, which checks a job's connection against
    /// <see cref="BellhopOptions.DestinationAllowlist"/> and the private-address rule again and connects only to the
    /// addresses it checked; the application's own requests through the registration connect as usual. With another
    /// primary handler, a ConnectCallback of the application's own, or a proxy, only the check made before each request
    /// holds, so a name that resolves to a private address only when the connection is made is not caught.
    /// </para>
    /// <para>
    /// Microsoft.Extensions.Http's own logging of this registration writes no header value. A primary handler that keeps
    /// cookies (the default one does) shares them among all the jobs that use the registration.
    /// </para>
    /// </remarks>
    /// <param name="builder">The named registration, from <c>services.AddHttpClient(name)</c>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">The builder configures every client rather than a named registration.</exception>
    public static IHttpClientBuilder UseForBellhopHttpJobs(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ConfigureHttpClientDefaults hands out a builder without a name, which no job could reference.
        if (builder.Name is null)
        {
            throw new ArgumentException(
                "UseForBellhopHttpJobs opts one named registration in; call it on services.AddHttpClient(name), not on the defaults of every client.",
                nameof(builder));
        }

        HttpJobClients.OptIn(builder.Services, builder.Name);
        return builder.RedactLoggedHeaders(static _ => true);
    }
}
