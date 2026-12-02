namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A Redis container of one test class's own, which the class may restart: the suite's shared server is never
/// restarted. When the suite was given a server (<see cref="RedisServer.ConnectionVariable"/>) there is none, and the
/// tests that need it skip.
/// </summary>
public sealed class DedicatedRedisServer() : RedisServer(dedicated: true)
{
    /// <summary>Restarts the server: it comes back empty, with an empty script cache, on the same port.</summary>
    public Task RestartAsync() => RestartContainerAsync();
}
