using System.Net;

namespace Bellhop.Http;

/// <summary>Resolves a destination host name for the private-address rule; replaced in tests to control name resolution.</summary>
internal interface IHostResolver
{
    /// <summary>The addresses the name resolves to.</summary>
    /// <param name="host">The host name, in its ASCII (punycode) form.</param>
    /// <param name="ct">Cancels the resolution.</param>
    /// <exception cref="System.Net.Sockets.SocketException">The name could not be resolved.</exception>
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}
