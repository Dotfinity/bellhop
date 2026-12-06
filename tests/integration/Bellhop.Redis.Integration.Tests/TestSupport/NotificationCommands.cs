namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// What a node with Redis notifications may send to Redis: PUBLISH of "1" on its namespace's wake channel or the controls
/// channel, SUBSCRIBE and UNSUBSCRIBE of those, and what the client library sends of its own to connect and keep alive,
/// none of which names a key. Anything else, a read of a key above all, breaks the rule that the configured store is the
/// only source of truth.
/// </summary>
/// <remarks>
/// The channel names are built here from the documented layout, not taken from the code under test, so a node that
/// publishes on another channel fails too.
/// </remarks>
internal static class NotificationCommands
{
    // What StackExchange.Redis sends of its own on a connection, none of which reads or writes a key. The GET of its
    // tie-breaker key is left out on purpose: a node's own multiplexer must not send it.
    private static readonly HashSet<string> _handshake = new(StringComparer.Ordinal)
    {
        "AUTH", "HELLO", "PING", "ECHO", "INFO", "QUIT", "ROLE",
    };

    /// <summary>The wake channel of <paramref name="namespaceName"/> under <paramref name="prefix"/>.</summary>
    public static string WakeChannel(string prefix, string namespaceName = "default") => $"{prefix}{{_shared}}{{{namespaceName}}}:wake";

    /// <summary>The controls channel under <paramref name="prefix"/>.</summary>
    public static string ControlsChannel(string prefix) => $"{prefix}{{_shared}}:controls";

    /// <summary>
    /// Every line of the nodes' connections that breaks the rule, quoted; empty when they kept it.
    /// </summary>
    /// <param name="lines">The recording, each line with its client's name.</param>
    /// <param name="isNode">Whether a client name is one of the nodes' notification connections.</param>
    /// <param name="prefix">The prefix the nodes were configured with.</param>
    /// <param name="namespaceName">The nodes' namespace.</param>
    public static IReadOnlyList<string> Violations(
        IEnumerable<AttributedLine> lines, Func<string, bool> isNode, string prefix, string namespaceName = "default")
    {
        var channels = new HashSet<string>(StringComparer.Ordinal) { WakeChannel(prefix, namespaceName), ControlsChannel(prefix) };
        var violations = new List<string>();
        foreach (var (line, name, _, _) in lines)
        {
            if (name is null || !isNode(name))
            {
                continue;
            }

            var problem = line switch
            {
                { IsLua: true } => "a node runs no script",
                { Command: "PUBLISH" } when line.Arguments.Count != 3 || !channels.Contains(line.Arguments[1]) => "a node publishes only on its wake channel and the controls channel",
                { Command: "PUBLISH" } when line.Arguments[2] != "1" => "a node publishes only \"1\"",
                { Command: "PUBLISH" } => null,
                { Command: "SUBSCRIBE" or "UNSUBSCRIBE" } when line.Arguments.Skip(1).All(c => channels.Contains(c) || c == RecordingChecks.ConfigurationChannel) => null,
                { Command: "SUBSCRIBE" or "UNSUBSCRIBE" } => "a node subscribes only to its wake channel and the controls channel",
                { Command: "CLIENT", Subcommand: "SETNAME" or "SETINFO" or "ID" } => null,
                { Command: "CONFIG", Subcommand: "GET" } => null,
                { Command: "CLUSTER", Subcommand: "NODES" or "SLOTS" or "SHARDS" } => null,
                _ when _handshake.Contains(line.Command) => null,
                _ => "a node sends Redis only PUBLISH, SUBSCRIBE and UNSUBSCRIBE: it never reads or writes a key",
            };
            if (problem is not null)
            {
                violations.Add($"{problem}: [{name}] {line.Text}");
            }
        }

        return violations;
    }
}
