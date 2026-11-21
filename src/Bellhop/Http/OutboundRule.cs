namespace Bellhop.Http;

/// <summary>The rule of Bellhop's outbound calls that refused a request.</summary>
public enum OutboundRule
{
    /// <summary>The destination host is not on <see cref="BellhopOptions.DestinationAllowlist"/>.</summary>
    DestinationAllowlist = 0,

    /// <summary>
    /// The destination host is covered only by a wildcard entry of the allowlist and resolves to a private-network,
    /// loopback, link-local or other address that is not globally reachable.
    /// </summary>
    PrivateAddress = 1,

    /// <summary>The job's payload carries credentials: an Authorization, Proxy-Authorization or Cookie header, or URL user information.</summary>
    PayloadCredentials = 2,
}
