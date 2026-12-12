using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;

namespace Bellhop.Http;

/// <summary>
/// The addresses the private-address rule refuses: every one that is not globally reachable, so private networks,
/// loopback, link-local (the cloud metadata address 169.254.169.254 among them), carrier-grade NAT, multicast and
/// reserved ranges, the local-use NAT64 prefix 64:ff9b:1::/48 and the discard-only prefix 100::/64, and an IPv6 address
/// that embeds such an IPv4 address.
/// </summary>
internal static class PrivateAddresses
{
    private static readonly ImmutableArray<IPNetwork> _v4 =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
    ];

    private static readonly ImmutableArray<IPNetwork> _v6 =
    [
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("fec0::/10"),
        IPNetwork.Parse("ff00::/8"),

        // Teredo tunnels to an address that cannot be judged from the outer one.
        IPNetwork.Parse("2001::/32"),

        // Local-use NAT64 translates within one network, by a mapping that cannot be judged from outside it.
        IPNetwork.Parse("64:ff9b:1::/48"),

        // Discard-only: never routed beyond the network that drops it.
        IPNetwork.Parse("100::/64"),
    ];

    // These carry an IPv4 address, which decides: ::/96 is IPv4-compatible (:: and ::1 included), 64:ff9b::/96 NAT64.
    private static readonly IPNetwork _compatible = IPNetwork.Parse("::/96");
    private static readonly IPNetwork _nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork _sixToFour = IPNetwork.Parse("2002::/16");

    public static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
                return _v4.Any(network => network.Contains(address));

            case AddressFamily.InterNetworkV6:
                if (address.IsIPv4MappedToIPv6)
                {
                    return IsPrivate(address.MapToIPv4());
                }

                // Contains leaves out the scope id, which says only which interface a link-local address is on.
                if (_compatible.Contains(address) || _nat64.Contains(address))
                {
                    return IsPrivate(new IPAddress(address.GetAddressBytes().AsSpan(12, 4)));
                }

                if (_sixToFour.Contains(address))
                {
                    return IsPrivate(new IPAddress(address.GetAddressBytes().AsSpan(2, 4)));
                }

                return _v6.Any(network => network.Contains(address));

            default:
                // An address family nothing here knows cannot be shown to be public.
                return true;
        }
    }
}
