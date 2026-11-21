using System.Net;
using System.Net.Sockets;
using Bellhop.Hosting;

namespace Bellhop.Http;

/// <summary>
/// <see cref="BellhopOptions.DestinationAllowlist"/> read into canonical hosts: exact entries, and wildcard entries
/// (<c>*.example.com</c>) that cover every subdomain at any depth but not the domain itself, and never an IP address.
/// </summary>
/// <remarks>
/// Hosts are compared as <see cref="Canonical(Uri, out bool)"/> gives them: a name lower-case, in its ASCII (punycode)
/// form and without a trailing dot; an IP address in its standard text, as Uri already reads decimal, octal and hex
/// IPv4 forms. Immutable, so one instance serves every request.
/// </remarks>
internal sealed class OutboundAllowlist
{
    private readonly HashSet<string> _exact;
    private readonly string[] _suffixes;

    private OutboundAllowlist(HashSet<string> exact, string[] suffixes)
    {
        _exact = exact;
        _suffixes = suffixes;
    }

    /// <summary>Reads entries <see cref="FindProblem"/> accepted.</summary>
    /// <exception cref="InvalidOperationException">An entry is not valid.</exception>
    public static OutboundAllowlist Read(IReadOnlyList<string>? entries)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var suffixes = new List<string>();
        for (var i = 0; entries is not null && i < entries.Count; i++)
        {
            if (ReadEntry(entries[i], out var host, out var isWildcard) is { } problem)
            {
                throw new InvalidOperationException($"{BellhopOptions.SectionName}:{nameof(BellhopOptions.DestinationAllowlist)}:{i} is not valid. {problem}");
            }

            if (isWildcard)
            {
                suffixes.Add("." + host);
            }
            else
            {
                exact.Add(host);
            }
        }

        return new OutboundAllowlist(exact, [.. suffixes]);
    }

    /// <summary>Why the entries are not a valid allowlist, naming the first bad entry; null when they are.</summary>
    public static string? FindProblem(IReadOnlyList<string>? entries)
    {
        if (entries is null)
        {
            return "It is null; assign an empty list for an allowlist that allows no host.";
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (ReadEntry(entries[i], out _, out _) is { } problem)
            {
                return $"Entry {i} is not valid. {problem}";
            }
        }

        return null;
    }

    /// <summary>The host as entries are compared with it; <paramref name="isAddress"/> says it is an IP address.</summary>
    public static string Canonical(Uri destination, out bool isAddress)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var host = destination.IdnHost;
        isAddress = destination.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        if (isAddress && IPAddress.TryParse(Uri.UnescapeDataString(host), out var address))
        {
            return address.ToString();
        }

        return TrimDot(host.ToLowerInvariant());
    }

    /// <summary>Whether the host is itself an entry, which permits it whatever it resolves to.</summary>
    public bool IsEntry(string host) => _exact.Contains(host);

    /// <summary>Whether a wildcard entry covers the host, a name; an IP address never is.</summary>
    public bool IsCoveredByWildcard(string host, bool isAddress) =>
        !isAddress && Array.Exists(_suffixes, suffix => host.EndsWith(suffix, StringComparison.Ordinal));

    private static string? ReadEntry(string? entry, out string host, out bool isWildcard)
    {
        host = string.Empty;
        isWildcard = false;
        if (entry is null)
        {
            return "It is null.";
        }

        var quoted = ConfigurationText.Quote(entry);
        if (string.IsNullOrWhiteSpace(entry) || entry.Trim().Length != entry.Length)
        {
            return $"{quoted} is blank or starts or ends with white space.";
        }

        if (entry.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return $"{quoted} holds white space or a control character.";
        }

        if (entry.AsSpan().IndexOfAny("/\\?#@") >= 0)
        {
            return $"{quoted} has a scheme, path, query, fragment or user information; give the host name only, such as api.example.com.";
        }

        var name = entry;
        if (entry.StartsWith("*.", StringComparison.Ordinal))
        {
            isWildcard = true;
            name = entry[2..];
        }

        if (name.Contains('*', StringComparison.Ordinal))
        {
            return $"{quoted} has a wildcard that is not its leading label; write it as *.example.com, which covers every subdomain of example.com.";
        }

        if (TryReadAddress(name, out var address))
        {
            if (isWildcard)
            {
                return $"{quoted} puts a wildcard over an IP address; give the address itself.";
            }

            host = address.ToString();
            return null;
        }

        if (name.AsSpan().IndexOfAny("[]:") >= 0)
        {
            return $"{quoted} has a scheme or a port, or is not a valid IP address; give the host name only, without a port.";
        }

        if (!Uri.TryCreate($"http://{name}/", UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.Dns)
        {
            return $"{quoted} is not a valid host name.";
        }

        host = TrimDot(uri.IdnHost.ToLowerInvariant());
        return host.Length == 0 ? $"{quoted} is not a valid host name." : null;
    }

    // An IPv6 address may be written with or without brackets; Uri reads the IPv4 forms the way URLs are read.
    private static bool TryReadAddress(string name, out IPAddress address)
    {
        address = IPAddress.None;
        var isBracketed = name is ['[', .., ']'];
        if (isBracketed || name.Contains(':', StringComparison.Ordinal))
        {
            // IPAddress also reads "[::1]:80", dropping the port, so a bracket may only enclose the whole address.
            var inner = isBracketed ? name[1..^1] : name;
            if (inner.AsSpan().IndexOfAny('[', ']') < 0 && IPAddress.TryParse(inner, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6)
            {
                address = v6;
                return true;
            }

            return false;
        }

        if (!Uri.TryCreate($"http://{name}/", UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.IPv4)
        {
            return false;
        }

        address = IPAddress.Parse(uri.IdnHost);
        return true;
    }

    private static string TrimDot(string host) => host.EndsWith('.') ? host[..^1] : host;
}
