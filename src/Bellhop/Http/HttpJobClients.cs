using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace Bellhop.Http;

/// <summary>
/// The names of the HttpClient registrations opted in for HTTP jobs. A job may reference only these, since
/// IHttpClientFactory hands out an unconfigured client for any other name without an error.
/// </summary>
internal sealed class HttpJobClients
{
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>Opts the named registration in; calling it again for the name changes nothing.</summary>
    public static void OptIn(IServiceCollection services, string name)
    {
        services.Configure<HttpJobClients>(clients => clients.Names.Add(name));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, HttpJobClientFilter>());

        // The filter needs the guard even when the registration is opted in without AddHttpJobs.
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        services.TryAddSingleton<DestinationGuard>();
    }
}
