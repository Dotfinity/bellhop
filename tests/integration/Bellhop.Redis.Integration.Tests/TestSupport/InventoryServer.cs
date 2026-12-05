namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A Redis container of one test class's own that records nothing until the class starts a recorder of its own: MONITOR
/// would otherwise hold every command of a seed of a million jobs. When the suite was given a server
/// (<see cref="RedisServer.ConnectionVariable"/>) there is none, and the class's tests skip.
/// </summary>
public sealed class InventoryServer() : RedisServer(dedicated: true, records: false);
