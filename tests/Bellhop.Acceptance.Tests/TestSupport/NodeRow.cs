namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A row of the bellhop.nodes table: a node that has sent a heartbeat.</summary>
internal sealed record NodeRow(string Node, IReadOnlyList<string> Names, DateTimeOffset LastHeartbeatAt);
