namespace Bellhop.Dashboard.Tests.Network;

/// <summary>
/// One event an <see cref="OutboundNetworkListener"/> heard, with its payload by name, and where it came from: whether
/// it was raised on the flow the test marked, the managed thread, the current activity and the stack that raised it.
/// </summary>
internal sealed record NetworkEvent(
    string Source,
    string Name,
    IReadOnlyDictionary<string, object?> Payload,
    bool OnMarkedFlow,
    int ThreadId,
    string? Activity,
    string Stack)
{
    public override string ToString() =>
        $"{Source}/{Name}({string.Join(", ", Payload.Select(p => $"{p.Key}={p.Value}"))}) " +
        $"{(OnMarkedFlow ? "on the test's flow" : "off the test's flow")}, thread {ThreadId}, activity {Activity ?? "none"}, raised at:{Environment.NewLine}{Stack}";
}
