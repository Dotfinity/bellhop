namespace Bellhop.Http;

/// <summary>Why <see cref="DestinationGuard"/> refused a destination: the rule and the canonical host.</summary>
internal sealed record OutboundRefusal(OutboundRule Rule, string Host)
{
    private const string Option = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.DestinationAllowlist)}";

    /// <summary>The exception that dead-letters the job, naming the rule and the host and nothing else of the request.</summary>
    public OutboundRequestRefusedException ToException() => new(Rule, Host, Rule switch
    {
        OutboundRule.DestinationAllowlist =>
            $"The destination host {Host} is not on the destination allowlist ({Option}), so the request was not sent. " +
            "Add the host, or a wildcard entry such as *.example.com that covers it, to the allowlist.",
        OutboundRule.PrivateAddress =>
            $"The destination host {Host} resolves to a private-network or loopback address, and only a wildcard entry of the " +
            $"destination allowlist ({Option}) covers it, so the private-address rule refused it and the request was not sent. " +
            "Add the host itself to the allowlist to permit it.",
        _ => throw new ArgumentOutOfRangeException(nameof(Rule), Rule, "The destination guard refuses by the allowlist and the private-address rule only."),
    });
}
