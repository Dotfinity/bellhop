namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A recorded command with the client name of the connection that sent it.</summary>
/// <param name="Line">The command.</param>
/// <param name="Name">
/// The client name the connection gave itself (CLIENT SETNAME, or HELLO's SETNAME); for a command a script ran, the
/// name of the connection that ran the script; null when the recording names no client for the connection.
/// </param>
/// <param name="Parent">For a command a script ran, the index of the line that ran the script; otherwise -1.</param>
/// <param name="Connection">
/// The connection that sent the line, numbered in the recording: an address's connections differ once it is reused.
/// For a command a script ran, the connection that ran the script; -1 when there is none.
/// </param>
internal sealed record AttributedLine(MonitorLine Line, string? Name, int Parent, int Connection);
