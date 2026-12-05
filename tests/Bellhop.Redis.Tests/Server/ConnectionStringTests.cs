using Bellhop.Redis.Server;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The store keeps its keys in database 0 only: a connection string naming another default
/// database fails the start, saying so without repeating the connection string and its password; database 0 named or
/// left out is accepted; and on the application's multiplexer the store uses database 0 whatever its default.
/// </summary>
public sealed class ConnectionStringTests(RedisServer server) : RedisTest(server)
{
    [Theory]
    [Trait("Req", "TECH-54")]
    [InlineData(1)]
    [InlineData(15)]
    public async Task ConnectionStringNamingAnotherDatabase_FailsTheStart_WithoutRepeatingThePassword(int database)
    {
        var connectionString = Scope.ConnectionString($"defaultDatabase={database}");
        await using var host = RedisHost.Create(b => b.UseRedis(connectionString, o => o.KeyPrefix = Scope.Prefix).AddClient());

        var failure = await host.TryStartAsync();

        var refusal = Chain(failure!).OfType<ArgumentException>().Should().ContainSingle().Subject;
        refusal.ParamName.Should().Be("connectionString");
        refusal.Message.Should().StartWith(
            $"The Redis connection string given to UseRedis sets defaultDatabase={database}, but the Bellhop store keeps its keys in database 0 only");
        SecretScan.Find(failure!.ToString()).Should().BeEmpty("the connection string's password is never put in a message");
        (await Scope.RecordedAsync()).Should().BeEmpty("the store refused the connection string before it connected");
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    public void ConnectionNamingAnotherDatabase_IsRefusedWhenTheStoreIsCreated()
    {
        var refusal = FluentActions.Invoking(() => new RedisConnection($"127.0.0.1:1,password={SecretScan.CanaryPassword},defaultDatabase=2"))
            .Should().Throw<ArgumentException>().Which;

        refusal.Message.Should().Contain("defaultDatabase=2").And.NotContain(SecretScan.CanaryPassword);
    }

    [Theory]
    [Trait("Req", "TECH-53")]
    [InlineData("connectTimeout=not-a-number-7f3c")]
    [InlineData("password-right-half-91ad=x")]
    public async Task UnreadableConnectionString_FailsTheStart_RepeatingNoPartOfIt(string unreadable)
    {
        // The second reads as a password holding a comma, whose right half the client takes for a keyword.
        const string host = "redis-unreadable.internal:6380";
        var connectionString = $"{host},password={SecretScan.CanaryPassword},{unreadable}";
        var parts = new[] { host, SecretScan.CanaryPassword, unreadable.Split('=')[0], unreadable.Split('=')[1] }.Where(p => p != "connectTimeout" && p.Length > 1).ToList();
        await using var redis = RedisHost.Create(b => b.UseRedis(connectionString).AddClient());

        var direct = FluentActions.Invoking(() => new RedisConnection(connectionString)).Should().Throw<ArgumentException>().Which;
        var failure = await redis.TryStartAsync();

        direct.ParamName.Should().Be("connectionString");
        direct.Message.Should().StartWith("The Redis connection string given to UseRedis cannot be read: StackExchange.Redis refused one of its keywords or values.");
        direct.InnerException.Should().BeNull("the client's own message may quote the password");
        var refusal = Chain(failure!).OfType<ArgumentException>().Should().ContainSingle().Subject;
        refusal.Message.Should().Be(direct.Message);
        foreach (var part in parts)
        {
            failure!.ToString().Should().NotContain(part);
        }
    }

    [Theory]
    [Trait("Req", "TECH-54")]
    [InlineData("defaultDatabase=0")]
    [InlineData(null)]
    public async Task ConnectionStringNamingDatabaseZeroOrNone_IsAccepted(string? setting)
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(setting), o => o.KeyPrefix = Scope.Prefix).AddClient());

        (await host.TryStartAsync()).Should().BeNull();

        (await Server.AdminDatabase.HashGetAsync(Scope.Prefix + "{_shared}:store", "layout")).ToString().Should().Be("1");
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-53")]
    public async Task ApplicationsMultiplexerWithAnotherDefaultDatabase_TheStoreStillUsesDatabaseZero()
    {
        if (Server.Target.Topology == RedisTopology.Cluster)
        {
            Assert.Skip("The run's topology is Cluster, which has database 0 only, so there is no other database to look into.");
        }

        var application = await Scope.ConnectAsync("defaultDatabase=3");
        var store = Scope.CreateStore(application);

        await store.MigrateAsync(Ct);

        (await Server.AdminDatabase.HashGetAsync(Scope.Prefix + "{_shared}:store", "layout")).ToString().Should().Be("1");
        var inThree = new List<string>();
        await foreach (var key in Server.AdminServer.KeysAsync(3, Scope.Prefix + "*"))
        {
            inThree.Add(key.ToString());
        }

        inThree.Should().BeEmpty("nothing is written to the multiplexer's default database");
        (await Scope.RecordedAsync()).Should().NotBeEmpty().And.OnlyContain(l => l.Database == 0);
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-53")]
    public async Task ApplicationUsingAnotherDatabaseOnTheMultiplexerItShares_TheClientLibrarySwitchesDatabases_AndTheStoreStaysOnZero()
    {
        if (Server.Target.Topology == RedisTopology.Cluster || Server.Target.Acl)
        {
            Assert.Skip(Server.Target.Topology == RedisTopology.Cluster
                ? "The run's topology is Cluster, which has database 0 only, so there is no other database to switch to."
                : $"The stores connect as {RedisAclGrants.User}, which may not SELECT nor write the application's own key.");
        }

        var application = await Scope.ConnectAsync("defaultDatabase=3");
        var key = Scope.Stem + "-the-applications-key";
        var store = Scope.CreateStore(application);

        await application.GetDatabase().StringSetAsync(key, "the application's");
        await store.MigrateAsync(Ct);
        var read = await application.GetDatabase().StringGetAsync(key);

        read.ToString().Should().Be("the application's");
        var recorded = await Scope.RecordedAsync();
        recorded.Should().Contain(l => l.Command == "SELECT", "the client library switches the shared connection between the two databases");
        recorded.Where(l => !l.IsLua && RecordingChecks.KeysOf(l).Any(k => k.StartsWith(Scope.Prefix, StringComparison.Ordinal)))
            .Should().NotBeEmpty().And.OnlyContain(l => l.Database == 0, "the store's own commands run on database 0");
        (await Server.AdminDatabase.HashGetAsync(Scope.Prefix + "{_shared}:store", "layout")).ToString().Should().Be("1");
        await Server.Admin.GetDatabase(3).KeyDeleteAsync(key);
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
