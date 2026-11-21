using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Bellhop.Http;

/// <summary>
/// The destination rules every outbound call obeys before it is sent: the destination allowlist, and the private-address
/// rule for a host that only a wildcard entry covers. A host that is itself an entry is permitted without resolving it.
/// </summary>
/// <remarks>
/// The check is made on the host name and its resolution before the request, not on the address the connection
/// reaches, so a name that resolves differently at connect time (DNS rebinding) is not caught. Thread-safe.
/// </remarks>
internal sealed class DestinationGuard
{
    private readonly IHostResolver _resolver;

    // Read on first use: the options are validated at start, and this guard may be built before that.
    private readonly Lazy<OutboundAllowlist> _allowlist;

    public DestinationGuard(IOptions<BellhopOptions> options, IHostResolver resolver)
    {
        _resolver = resolver;
        _allowlist = new Lazy<OutboundAllowlist>(() => OutboundAllowlist.Read(options.Value.DestinationAllowlist));
    }

    /// <summary>Why the destination is refused; null when the request may be sent.</summary>
    /// <exception cref="HttpRequestException">The host covered by a wildcard entry could not be resolved.</exception>
    public async ValueTask<OutboundRefusal?> CheckAsync(Uri destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var host = OutboundAllowlist.Canonical(destination, out var isAddress);
        var allowlist = _allowlist.Value;
        if (allowlist.IsEntry(host))
        {
            return null;
        }

        if (!allowlist.IsCoveredByWildcard(host, isAddress))
        {
            return new OutboundRefusal(OutboundRule.DestinationAllowlist, host);
        }

        var addresses = await ResolveAsync(host, ct).ConfigureAwait(false);
        return Array.Exists(addresses, PrivateAddresses.IsPrivate) ? new OutboundRefusal(OutboundRule.PrivateAddress, host) : null;
    }

    // A name that does not resolve is an ordinary failure, as the connection would have failed: retrying can succeed.
    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        IPAddress[]? addresses;
        try
        {
            addresses = await _resolver.ResolveAsync(host, ct).ConfigureAwait(false);
        }
        catch (SocketException exception)
        {
            throw new HttpRequestException(
                HttpRequestError.NameResolutionError, $"The destination host {host} could not be resolved ({exception.SocketErrorCode}).", exception);
        }

        return addresses is { Length: > 0 }
            ? addresses
            : throw new HttpRequestException(HttpRequestError.NameResolutionError, $"The destination host {host} resolved to no address.");
    }
}
