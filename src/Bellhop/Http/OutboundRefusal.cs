namespace Bellhop.Http;

/// <summary>
/// Why a destination was refused: the rule and the canonical host, and the registration whose own hosts left it out
/// when that is why.
/// </summary>
internal sealed record OutboundRefusal(OutboundRule Rule, string Host, string? ClientName = null)
{
    private const string _option = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.DestinationAllowlist)}";

    /// <summary>The exception that dead-letters the job, naming the rule and the host and nothing else of the request.</summary>
    public OutboundRequestRefusedException ToException() => new(Rule, Host, Rule switch
    {
        OutboundRule.DestinationAllowlist when ClientName is not null =>
            $"The destination host {Host} is not one of the hosts the HttpClient registration \"{ClientName}\" was opted in for " +
            "with UseForBellhopHttpJobs(hosts), so no request was sent to that host. Send it through a registration for that " +
            "host, or add the host to this registration's hosts.",
        OutboundRule.DestinationAllowlist =>
            $"The destination host {Host} is not on the destination allowlist ({_option}), so the request was refused before it was sent. " +
            "Add the host, or a wildcard entry such as *.example.com that covers it, to the allowlist.",
        OutboundRule.PrivateAddress =>
            $"The destination host {Host} resolves to a private-network or loopback address, and only a wildcard entry of the " +
            $"destination allowlist ({_option}) covers it, so the private-address rule refused the request before it was sent. " +
            "Add the host itself to the allowlist to permit it.",
        _ => throw new ArgumentOutOfRangeException(nameof(Rule), Rule, "The destination guard refuses by the allowlist and the private-address rule only."),
    });
}
