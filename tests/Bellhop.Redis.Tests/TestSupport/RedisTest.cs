namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A test against the shared server, with a <see cref="RedisTestScope"/> of its own. After the test the scope checks
/// every command the test's stores sent and every key under its prefix, so each test proves the command, script and
/// layout rules on what it ran; a broken rule fails the test.
/// </summary>
public abstract class RedisTest(RedisServer server) : IAsyncLifetime
{
    private RedisTestScope? _scope;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected RedisServer Server => server;

    internal RedisTestScope Scope => _scope ?? throw new InvalidOperationException("The scope is created before the test runs.");

    /// <summary>True for a test of the default prefix "bellhop:", which runs in <see cref="ServerWideTests"/>.</summary>
    protected virtual bool UsesDefaultPrefix => false;

    /// <summary>
    /// False for a test class that starts from a server without the default namespace's generation marker, which the
    /// scope otherwise seeds (<see cref="RedisTestScope.SeedGenerationAsync"/>).
    /// </summary>
    protected virtual bool SeedsGeneration => true;

    public async ValueTask InitializeAsync() => _scope = await RedisTestScope.CreateAsync(server, UsesDefaultPrefix, SeedsGeneration);

    public async ValueTask DisposeAsync()
    {
        if (_scope is not null)
        {
            await _scope.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }
}
