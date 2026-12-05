using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// A store with no prefix configured keeps every key under "bellhop:". The tests run alone, so the keys under the
/// default prefix are only theirs, and the scope's checks hold every key the store touched to the default prefix.
/// </summary>
[Collection(ServerWideTests.Name)]
public sealed class DefaultPrefixTests(RedisServer server) : RedisTest(server)
{
    // Its tests check that nothing but what they name is written, and none claims.
    protected override bool SeedsGeneration => false;

    protected override bool UsesDefaultPrefix => true;

    [Fact]
    [Trait("Req", "TECH-68")]
    [Trait("Req", "TECH-56")]
    public async Task HostWithNoPrefixConfigured_WritesItsKeysUnderBellhop_AndNothingElse()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString()).AddClient());

        await host.StartAsync();

        (await Scope.KeysAsync()).Should().Equal("bellhop:{_shared}:store");
        var touched = (await Scope.RecordedAsync()).Where(l => !RecordingChecks.IsConnectionManagement(l)).SelectMany(RecordingChecks.KeysOf).ToList();
        touched.Should().NotBeEmpty().And.OnlyContain(k => k.StartsWith("bellhop:{_shared}:", StringComparison.Ordinal));
        (await Server.AdminDatabase.HashGetAsync("bellhop:{_shared}:store", "layout")).ToString().Should().Be("1");
    }

    [Fact]
    [Trait("Req", "TECH-68")]
    public async Task StoreWithNoPrefixConfigured_UsesBellhop()
    {
        var store = Scope.Own(new RedisJobStore(new RedisConnection(Scope.ConnectionString()), new RedisStoreOptions(), new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance));

        await store.MigrateAsync(Ct);

        (store.Keys.Store.ToString(), store.Keys.MigrationLock.ToString()).Should().Be(("bellhop:{_shared}:store", "bellhop:{_shared}:migration-lock"));
        (await Scope.KeysAsync()).Should().Equal("bellhop:{_shared}:store");
    }
}
