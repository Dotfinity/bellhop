using Bellhop;
using Bellhop.Http;

#pragma warning disable IDE0130 // In the namespace it extends, so UseForBellhopHttpJobs needs no using.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Opts named HttpClient registrations in for Bellhop's HTTP jobs and webhook notification channels.</summary>
public static class BellhopHttpClientBuilderExtensions
{
    /// <summary>
    /// Lets HTTP jobs and webhook notification channels send through this named registration, referenced by its name in
    /// <see cref="HttpRequestJob.ClientName"/> and <see cref="Bellhop.Notifications.NotificationChannel.ClientName"/>. Put
    /// the credentials and other secrets a job or a webhook needs here, in a delegating handler or the default request
    /// headers, never in the job's payload or the channel's URL.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bellhop follows redirects itself, under <see cref="BellhopOptions.MaxRedirects"/> and only to the same host, so it
    /// turns automatic redirects off on this registration's primary handler after the rest of its configuration, when the
    /// handler is a SocketsHttpHandler or an HttpClientHandler. A primary handler of another type must not follow
    /// redirects itself. The registration's HttpClient timeout is not used: each job's own timeout is, and a webhook
    /// channel's fixed 10 seconds.
    /// </para>
    /// <para>
    /// When the primary handler is a SocketsHttpHandler (the default one of <c>AddHttpClient(name)</c> is) without a
    /// ConnectCallback, Bellhop sets one, which checks the connection of a job or a webhook against
    /// <see cref="BellhopOptions.DestinationAllowlist"/> and the private-address rule again and connects only to the
    /// addresses it checked; the application's own requests through the registration connect as usual. With another
    /// primary handler, a ConnectCallback of the application's own, or a proxy, only the check made before each request
    /// holds, so a name that resolves to a private address only when the connection is made is not caught.
    /// </para>
    /// <para>
    /// It removes Microsoft.Extensions.Http's own logging of the registration (<c>RemoveAllLoggers()</c>), the loggers
    /// added before it included, because that logging writes each request's URL with its path, which for a webhook
    /// channel is a secret. A logger added after it logs again, with every header value redacted. A primary handler that
    /// keeps cookies (the default one does) shares them among all the jobs that use the registration.
    /// </para>
    /// </remarks>
    /// <param name="builder">The named registration, from <c>services.AddHttpClient(name)</c>.</param>
    /// <param name="hosts">
    /// The hosts jobs and webhooks may send to through this registration, in the syntax of
    /// <see cref="BellhopOptions.DestinationAllowlist"/>, which must permit them too. A job whose URL host, or a followed
    /// redirect's, none of them covers is refused before anything is sent to it. None, the default, lets jobs send through
    /// the registration to any host the allowlist permits, so a registration that carries credentials should list its
    /// hosts: a job's payload chooses its URL and its registration separately. Calling it again for the registration adds
    /// its hosts to the earlier ones.
    /// </param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">
    /// The builder configures every client rather than a named registration, or a host entry is not valid.
    /// </exception>
    public static IHttpClientBuilder UseForBellhopHttpJobs(this IHttpClientBuilder builder, params string[] hosts)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(hosts);

        // ConfigureHttpClientDefaults hands out a builder without a name, which no job could reference.
        if (builder.Name is null)
        {
            throw new ArgumentException(
                "UseForBellhopHttpJobs opts one named registration in; call it on services.AddHttpClient(name), not on the defaults of every client.",
                nameof(builder));
        }

        HttpJobClients.OptIn(builder.Services, builder.Name, hosts);

        // That logging writes each request's URL with its path, which for a webhook channel is the secret; Bellhop logs
        // its own events, naming the host only. Headers stay redacted for a logger the application adds back later.
        return builder.RedactLoggedHeaders(static _ => true).RemoveAllLoggers();
    }
}
