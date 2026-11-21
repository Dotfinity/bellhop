using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Bellhop.Http;

/// <summary>
/// The destination rules every outbound call obeys: the destination allowlist, and the private-address rule for a host
/// that only a wildcard entry covers. A host that is itself an entry is permitted without resolving it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CheckAsync"/> checks the host and its resolution before each request. <see cref="ConnectAsync"/>, the
/// ConnectCallback installed on an opted-in registration's SocketsHttpHandler, checks again when the connection is made,
/// and connects only to the addresses it checked, so a name that resolves differently by then (DNS rebinding) is refused.
/// </para>
/// <para>
/// Only the check before the request holds for a primary handler that is not a SocketsHttpHandler, one with a
/// ConnectCallback of the application's own, and a connection made through a proxy. Thread-safe.
/// </para>
/// </remarks>
internal sealed class DestinationGuard
{
    /// <summary>
    /// Marks the requests Bellhop sends itself through <see cref="OutboundHttp"/>, the only ones <see cref="ConnectAsync"/>
    /// checks.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> OutboundRequest = new("Bellhop.OutboundRequest");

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

    /// <summary>
    /// Connects a SocketsHttpHandler connection. For one of Bellhop's own requests made without a proxy, an exact entry connects
    /// as the handler would, a host only a wildcard entry covers is resolved once and connected to only when none of its
    /// addresses is private, and any other host is refused. Every other connection is made as the handler would.
    /// </summary>
    /// <exception cref="OutboundRequestRefusedException">The rules refuse the host; the handler wraps it.</exception>
    /// <exception cref="HttpRequestException">The host covered by a wildcard entry could not be resolved.</exception>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.InitialRequestMessage;
        if (!request.Options.TryGetValue(OutboundRequest, out var isOutbound) || !isOutbound
            || request.RequestUri is not { IsAbsoluteUri: true } destination)
        {
            return await ConnectSocketAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
        }

        var host = OutboundAllowlist.Canonical(destination, out var isAddress);

        // Through a proxy the connection goes to the proxy, whose address says nothing of the destination's: the check
        // made before the request is what holds then.
        if (!IsHost(context.DnsEndPoint.Host, host, isAddress))
        {
            return await ConnectSocketAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
        }

        var allowlist = _allowlist.Value;
        if (allowlist.IsEntry(host))
        {
            return await ConnectSocketAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
        }

        if (!allowlist.IsCoveredByWildcard(host, isAddress))
        {
            throw new OutboundRefusal(OutboundRule.DestinationAllowlist, host).ToException();
        }

        var addresses = await ResolveAsync(host, ct).ConfigureAwait(false);
        if (Array.Exists(addresses, PrivateAddresses.IsPrivate))
        {
            throw new OutboundRefusal(OutboundRule.PrivateAddress, host).ToException();
        }

        return await ConnectSocketAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
    }

    // As SocketsHttpHandler connects without a ConnectCallback.
    private static async ValueTask<Stream> ConnectSocketAsync(DnsEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // To the checked addresses only, so the connection cannot reach one a second resolution would give.
    private static async ValueTask<Stream> ConnectSocketAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // The handler connects to the URL's IdnHost, an IPv6 address without its brackets.
    private static bool IsHost(string endpointHost, string host, bool isAddress) =>
        isAddress
            ? IPAddress.TryParse(endpointHost.Trim('[', ']'), out var address) && address.ToString() == host
            : string.Equals(endpointHost.TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase);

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
