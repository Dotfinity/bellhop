using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace Bellhop.Http;

/// <summary>
/// The names of the HttpClient registrations opted in for HTTP jobs, and the hosts a registration is limited to. A job
/// may reference only these, since IHttpClientFactory hands out an unconfigured client for any other name without an
/// error.
/// </summary>
internal sealed class HttpJobClients
{
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>The host entries of each registration opted in with hosts; one without any is absent.</summary>
    public Dictionary<string, HashSet<string>> Hosts { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Opts the named registration in, limited to <paramref name="hosts"/> when there are any; calling it again for the
    /// name adds its hosts to the earlier ones.
    /// </summary>
    /// <exception cref="ArgumentException">A host entry is not valid.</exception>
    public static void OptIn(IServiceCollection services, string name, IReadOnlyList<string> hosts)
    {
        if (OutboundAllowlist.FindProblem(hosts) is { } problem)
        {
            throw new ArgumentException($"The hosts given for the HttpClient registration \"{name}\" are not valid. {problem}", nameof(hosts));
        }

        services.Configure<HttpJobClients>(clients =>
        {
            clients.Names.Add(name);
            if (hosts.Count > 0)
            {
                if (!clients.Hosts.TryGetValue(name, out var entries))
                {
                    clients.Hosts[name] = entries = new HashSet<string>(StringComparer.Ordinal);
                }

                entries.UnionWith(hosts);
            }
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, HttpJobClientFilter>());

        // The filter needs the guard even when the registration is opted in without AddHttpJobs.
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        services.TryAddSingleton<DestinationGuard>();
    }

    /// <summary>
    /// Why the registration may not send to the destination: it is limited to hosts, and none of them covers the
    /// destination's; null when it may.
    /// </summary>
    public OutboundRefusal? Check(string name, Uri destination)
    {
        if (!Hosts.TryGetValue(name, out var entries))
        {
            return null;
        }

        // Validated when the registration was opted in, so reading them cannot fail.
        var hosts = OutboundAllowlist.Read([.. entries]);
        var host = OutboundAllowlist.Canonical(destination, out var isAddress);
        return hosts.IsEntry(host) || hosts.IsCoveredByWildcard(host, isAddress) ? null : new OutboundRefusal(OutboundRule.DestinationAllowlist, host, name);
    }
}
