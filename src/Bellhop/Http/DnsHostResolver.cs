using System.Net;

namespace Bellhop.Http;

/// <summary>Resolves names through the operating system, as the HttpClient's own connection does.</summary>
internal sealed class DnsHostResolver : IHostResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}
