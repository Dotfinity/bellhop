using System.Net;
using Bellhop.Http;

namespace Bellhop.Tests.Http;

/// <summary>
/// The addresses the private-address rule refuses: every block's first and last address are in it, the addresses just
/// outside are not, and an IPv6 address that carries an IPv4 one (mapped, compatible, well-known NAT64, 6to4) is judged
/// by it; the local-use NAT64 and discard-only prefixes are private whatever they carry.
/// </summary>
public sealed class PrivateAddressesTests
{
    public static TheoryData<string, bool> V4Boundaries => new()
    {
        { "0.0.0.0", true }, { "0.255.255.255", true }, { "1.0.0.0", false },
        { "9.255.255.255", false }, { "10.0.0.0", true }, { "10.0.0.5", true }, { "10.255.255.255", true }, { "11.0.0.0", false },
        { "100.63.255.255", false }, { "100.64.0.0", true }, { "100.64.12.34", true }, { "100.127.255.255", true }, { "100.128.0.0", false },
        { "126.255.255.255", false }, { "127.0.0.0", true }, { "127.0.0.1", true }, { "127.255.255.255", true }, { "128.0.0.0", false },
        { "169.253.255.255", false }, { "169.254.0.0", true }, { "169.254.169.254", true }, { "169.254.255.255", true }, { "169.255.0.0", false },
        { "172.15.255.255", false }, { "172.16.0.0", true }, { "172.31.255.255", true }, { "172.32.0.0", false },
        { "191.255.255.255", false }, { "192.0.0.0", true }, { "192.0.0.255", true }, { "192.0.1.0", false },
        { "192.167.255.255", false }, { "192.168.0.0", true }, { "192.168.1.1", true }, { "192.168.255.255", true }, { "192.169.0.0", false },
        { "198.17.255.255", false }, { "198.18.0.0", true }, { "198.19.255.255", true }, { "198.20.0.0", false },
        { "223.255.255.255", false }, { "224.0.0.0", true }, { "239.255.255.255", true },
        { "240.0.0.0", true }, { "255.255.255.255", true },
        { "8.8.8.8", false }, { "93.184.216.34", false }, { "1.1.1.1", false },
    };

    public static TheoryData<string, bool> V6Boundaries => new()
    {
        // Loopback and unspecified are IPv4-compatible addresses of 0.0.0.1 and 0.0.0.0.
        { "::1", true }, { "::", true },

        // IPv4-mapped and IPv4-compatible: the embedded address decides.
        { "::ffff:127.0.0.1", true }, { "::ffff:10.0.0.5", true }, { "::ffff:169.254.169.254", true }, { "::ffff:8.8.8.8", false },
        { "::127.0.0.1", true }, { "::8.8.8.8", false },

        // NAT64 64:ff9b::/96.
        { "64:ff9b::a00:5", true }, { "64:ff9b::7f00:1", true }, { "64:ff9b::a9fe:a9fe", true }, { "64:ff9b::808:808", false },

        // Local-use NAT64 64:ff9b:1::/48, whatever it carries.
        { "64:ff9b:0:ffff:ffff:ffff:ffff:ffff", false }, { "64:ff9b:1::", true }, { "64:ff9b:1::a00:1", true }, { "64:ff9b:1::808:808", true },
        { "64:ff9b:1:ffff::1", true }, { "64:ff9b:1:ffff:ffff:ffff:ffff:ffff", true }, { "64:ff9b:2::", false },

        // Discard-only 100::/64.
        { "ff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", false }, { "100::", true }, { "100::1", true }, { "100::ffff:ffff:ffff:ffff", true },
        { "100:0:0:1::", false }, { "100:0:0:1::1", false },

        // 6to4 2002::/16, the IPv4 address in bits 16 to 47.
        { "2002:7f00:1::", true }, { "2002:a00:5::1", true }, { "2002:808:808::1", false },

        // Unique-local fc00::/7.
        { "fbff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", false }, { "fc00::", true }, { "fc00::1", true }, { "fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", true }, { "fe00::", false },

        // Link-local fe80::/10 and the old site-local fec0::/10, which together end at feff:...
        { "fe7f:ffff:ffff:ffff:ffff:ffff:ffff:ffff", false }, { "fe80::", true }, { "fe80::1", true }, { "febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff", true },
        { "fec0::", true }, { "feff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", true },

        // Multicast ff00::/8.
        { "ff00::", true }, { "ff02::1", true }, { "ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", true },

        // Teredo 2001::/32.
        { "2000:ffff:ffff:ffff:ffff:ffff:ffff:ffff", false }, { "2001::", true }, { "2001:0:ffff:ffff:ffff:ffff:ffff:ffff", true }, { "2001:1::", false },

        // Global unicast.
        { "2001:4860:4860::8888", false }, { "2606:4700:4700::1111", false },
    };

    [Theory]
    [Trait("Req", "INV-402")]
    [MemberData(nameof(V4Boundaries))]
    public void AnIPv4Address_IsPrivateExactlyInsideTheRefusedBlocks(string address, bool expected) =>
        PrivateAddresses.IsPrivate(IPAddress.Parse(address)).Should().Be(expected, address);

    [Theory]
    [Trait("Req", "INV-402")]
    [MemberData(nameof(V6Boundaries))]
    public void AnIPv6Address_IsPrivateExactlyInsideTheRefusedBlocks_OrWhenTheIPv4AddressItCarriesIs(string address, bool expected) =>
        PrivateAddresses.IsPrivate(IPAddress.Parse(address)).Should().Be(expected, address);

    [Fact]
    [Trait("Req", "INV-402")]
    public void ALinkLocalAddressWithAScopeId_IsPrivate_WhateverItsInterface()
    {
        var scoped = IPAddress.Parse("fe80::1%5");

        scoped.ScopeId.Should().Be(5);
        PrivateAddresses.IsPrivate(scoped).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "INV-402")]
    public void EveryIPv4Address_IsJudgedTheSameAsItsMappedIPv6Form() =>
        RandomCases.ForAll(2000, random =>
        {
            var bytes = new byte[4];
            random.NextBytes(bytes);
            var v4 = new IPAddress(bytes);

            PrivateAddresses.IsPrivate(v4.MapToIPv6()).Should().Be(PrivateAddresses.IsPrivate(v4), v4.ToString());
        });
}
