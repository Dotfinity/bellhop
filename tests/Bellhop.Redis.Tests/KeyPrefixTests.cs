using Microsoft.Extensions.Options;

namespace Bellhop.Redis.Tests;

/// <summary>
/// A configured prefix starts every key the store touches, and none starts with the default "bellhop:"; a prefix that
/// is not valid fails the start before the store connects; nodes of two namespaces on one prefix share the store-wide
/// layout version and nothing else.
/// </summary>
public sealed class KeyPrefixTests(RedisServer server) : RedisTest(server)
{
    // Its tests check that nothing but what they name is written, and none claims.
    protected override bool SeedsGeneration => false;

    [Fact]
    [Trait("Req", "TECH-68")]
    public async Task ConfiguredPrefix_StartsEveryKeyTheStoreTouches_AndNoneStartsWithBellhop()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();
        await host.Store.GetUtcNowAsync(Ct);

        var touched = (await Scope.RecordedAsync()).Where(l => !RecordingChecks.IsConnectionManagement(l)).SelectMany(RecordingChecks.KeysOf).ToList();
        touched.Should().NotBeEmpty().And.OnlyContain(k => k.StartsWith(Scope.Prefix, StringComparison.Ordinal) && !k.StartsWith("bellhop:", StringComparison.Ordinal));
        (await Scope.KeysAsync()).Should().Equal(Scope.Prefix + "{_shared}:store");
    }

    [Theory]
    [Trait("Req", "TECH-68")]
    [InlineData("")]
    [InlineData("my app:")]
    [InlineData("tenant{1}:")]
    public async Task InvalidPrefix_FailsTheStart_NamingTheOption_BeforeTheStoreConnects(string prefix)
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = prefix).AddClient());

        var failure = await host.TryStartAsync();

        failure.Should().NotBeNull();
        Chain(failure!).OfType<OptionsValidationException>().Should().ContainSingle()
            .Which.Message.Should().StartWith($"RedisStoreOptions.KeyPrefix is \"{prefix}\";").And.Contain("Set it in UseRedis");
        (await Scope.RecordedAsync()).Should().BeEmpty("the store refused the prefix before it connected");
    }

    // A host of a namespace other than the default reads the node records at start, which the store does not keep yet,
    // so the namespaces are the stores'.
    [Fact]
    [Trait("Req", "TECH-68")]
    [Trait("Req", "TECH-58")]
    public async Task StoresOfTwoNamespacesOnOnePrefix_ShareOnlyTheStoreWideLayoutVersion_AndComposeDisjointKeysOfOneTag()
    {
        var orders = Scope.CreateStore("orders");
        var billing = Scope.CreateStore("billing");

        (await orders.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(1);
        (await billing.MigrateAsync(Ct)).Should().BeEmpty("the layout version is the prefix's, recorded once for every namespace");
        await orders.GetUtcNowAsync(Ct);
        await billing.GetUtcNowAsync(Ct);

        (orders.Keys.Namespace("job:1").ToString(), billing.Keys.Namespace("job:1").ToString())
            .Should().Be(($"{Scope.Prefix}{{_shared}}{{orders}}:job:1", $"{Scope.Prefix}{{_shared}}{{billing}}:job:1"));
        HashSlots.Tag(orders.Keys.NamespaceRoute.ToString()).Should().Be("_shared").And.Be(HashSlots.Tag(billing.Keys.NamespaceRoute.ToString()));
        (await billing.GetSchemaAsync(Ct)).StoredVersion.Should().Be(1);
        (await Scope.KeysAsync()).Should().Equal(Scope.Prefix + "{_shared}:store");
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
