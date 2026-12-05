namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The tests that use the default prefix "bellhop:", or change the whole server (SCRIPT FLUSH): they run one at a time,
/// with no other test running.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ServerWideTests
{
    public const string Name = "Redis server-wide";
}
