namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A recorded command with the client name of the connection that sent it.</summary>
/// <param name="Line">The command.</param>
/// <param name="Name">
/// The client name the connection gave itself (CLIENT SETNAME, or HELLO's SETNAME); for a command a script ran, the
/// name of the connection that ran the script; null when the recording names no client for the address.
/// </param>
/// <param name="Parent">For a command a script ran, the index of the line that ran the script; otherwise -1.</param>
internal sealed record AttributedLine(MonitorLine Line, string? Name, int Parent);
