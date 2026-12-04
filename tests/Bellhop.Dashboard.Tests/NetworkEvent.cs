namespace Bellhop.Dashboard.Tests;

/// <summary>One event an <see cref="OutboundNetworkListener"/> heard, with its payload by name.</summary>
internal sealed record NetworkEvent(string Source, string Name, IReadOnlyDictionary<string, object?> Payload)
{
    public override string ToString() =>
        $"{Source}/{Name}({string.Join(", ", Payload.Select(p => $"{p.Key}={p.Value}"))})";
}
