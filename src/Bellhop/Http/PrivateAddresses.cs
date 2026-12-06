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
    // Numbers rather than IPNetwork, whose IPAddress is mutable and so cannot be shared by every Bellhop in the process.
    private static readonly ImmutableArray<Block> _v4 =
    [
        Block.Parse("0.0.0.0/8"),
        Block.Parse("10.0.0.0/8"),
        Block.Parse("100.64.0.0/10"),
        Block.Parse("127.0.0.0/8"),
        Block.Parse("169.254.0.0/16"),
        Block.Parse("172.16.0.0/12"),
        Block.Parse("192.0.0.0/24"),
        Block.Parse("192.168.0.0/16"),
        Block.Parse("198.18.0.0/15"),
        Block.Parse("224.0.0.0/4"),
        Block.Parse("240.0.0.0/4"),
    ];

    private static readonly ImmutableArray<Block> _v6 =
    [
        Block.Parse("fc00::/7"),
        Block.Parse("fe80::/10"),
        Block.Parse("fec0::/10"),
        Block.Parse("ff00::/8"),

        // Teredo tunnels to an address that cannot be judged from the outer one.
        Block.Parse("2001::/32"),

        // Local-use NAT64 translates within one network, by a mapping that cannot be judged from outside it.
        Block.Parse("64:ff9b:1::/48"),

        // Discard-only: never routed beyond the network that drops it.
        Block.Parse("100::/64"),
    ];

    // These carry an IPv4 address, which decides: ::/96 is IPv4-compatible (:: and ::1 included), 64:ff9b::/96 NAT64.
    private static readonly Block _compatible = Block.Parse("::/96");
    private static readonly Block _nat64 = Block.Parse("64:ff9b::/96");
    private static readonly Block _sixToFour = Block.Parse("2002::/16");

    public static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
                var v4 = Block.Number(address.GetAddressBytes());
                return _v4.Any(block => block.Contains(v4));

            case AddressFamily.InterNetworkV6:
                if (address.IsIPv4MappedToIPv6)
                {
                    return IsPrivate(address.MapToIPv4());
                }

                // The bytes leave out the scope id, which says only which interface a link-local address is on.
                var bytes = address.GetAddressBytes();
                var v6 = Block.Number(bytes);
                if (_compatible.Contains(v6) || _nat64.Contains(v6))
                {
                    return IsPrivate(new IPAddress(bytes.AsSpan(12, 4)));
                }

                if (_sixToFour.Contains(v6))
                {
                    return IsPrivate(new IPAddress(bytes.AsSpan(2, 4)));
                }

                return _v6.Any(block => block.Contains(v6));

            default:
                // An address family nothing here knows cannot be shown to be public.
                return true;
        }
    }

    /// <summary>A CIDR block: the addresses whose first <see cref="Length"/> of <see cref="Bits"/> bits are the prefix's.</summary>
    private readonly record struct Block(UInt128 Prefix, int Length, int Bits)
    {
        public static Block Parse(string cidr)
        {
            var network = IPNetwork.Parse(cidr);
            var bytes = network.BaseAddress.GetAddressBytes();
            return new Block(Number(bytes), network.PrefixLength, bytes.Length * 8);
        }

        public static UInt128 Number(ReadOnlySpan<byte> bytes)
        {
            UInt128 number = 0;
            foreach (var b in bytes)
            {
                number = (number << 8) | b;
            }

            return number;
        }

        /// <summary>Whether the address, a number of the block's width, is in it.</summary>
        public bool Contains(UInt128 address) =>
            Length == 0 || address >> (Bits - Length) == Prefix >> (Bits - Length);
    }
}
