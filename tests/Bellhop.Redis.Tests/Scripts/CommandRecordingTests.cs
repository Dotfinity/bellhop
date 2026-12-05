using Bellhop.Redis.Scripts;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Scripts;

/// <summary>
/// The server's recording of a test's commands, on which every Redis test checks the command, script and layout rules
/// after it: it holds the store's commands, its scripts' commands right after the calls that ran them, and the check
/// fails a test whose store breaks a rule.
/// </summary>
public sealed class CommandRecordingTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-61")]
    [Trait("Req", "TECH-126")]
    public async Task MigratingAnEmptyPrefix_IsRecordedAsTheLockOneTimeTheReadAndTheTwoScriptsWithTheirCommands()
    {
        var store = Scope.CreateStore();

        await store.MigrateAsync(Ct);

        // EVAL of a script's source appears only when the server did not have it cached; other tests share the cache.
        var lines = (await Scope.RecordedAsync()).Where(l => l.Command != "EVAL" && (l.IsLua || !RecordingChecks.IsConnectionManagement(l))).ToList();
        lines.Select(Shape).Should().Equal(
            "SET P{_shared}:migration-lock",
            "TIME",
            "HGET P{_shared}:store",
            "EVALSHA P{_shared}:store P{_shared}:migration-lock",
            "lua GET P{_shared}:migration-lock",
            "lua HGET P{_shared}:store",
            "lua HSET P{_shared}:store",
            "EVALSHA P{_shared}:migration-lock",
            "lua GET P{_shared}:migration-lock",
            "lua DEL P{_shared}:migration-lock");
        var token = lines[0].Arguments[2];
        var now = (await Server.ServerMicrosecondsAsync()).ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        lines[0].Arguments.Skip(3).Should().Equal("NX", "PX", "30000");
        lines[3].Arguments.Should().HaveCount(9).And.StartWith(["EVALSHA", RedisScripts.MigrateLayout.Sha1, "2"]);
        lines[3].Arguments.Skip(5).Should().HaveCount(4).And.EndWith([token, "0", "1"]);
        lines[3].Arguments[5].Should().MatchRegex($"^[0-9]{{{now}}}$", "ARGV[1] is the time in microseconds");
        lines[6].Arguments.Skip(2).Should().Equal("layout", "1");
        lines[7].Arguments.Skip(1).Should().Equal(RedisScripts.ReleaseMigrationLock.Sha1, "1", Scope.Prefix + "{_shared}:migration-lock", lines[3].Arguments[5], token);
        lines.Should().OnlyContain(l => l.Database == 0);
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    [Trait("Req", "TECH-56")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-61")]
    [Trait("Req", "TECH-68")]
    public async Task CommandsAgainstTheRules_SentOnAConnectionGivenToAStore_FailTheTest()
    {
        if (!Server.Records)
        {
            Assert.Skip(RedisServer.NotRecorded);
        }

        if (Server.Target.Acl || Server.Target.Topology == RedisTopology.Cluster)
        {
            Assert.Skip(
                "The test sends what the store never may on a store's connection: the ACL user is refused KEYS and keys outside " +
                "its prefix, and on a Cluster keys outside the stores' slot go to servers MONITOR does not watch. The checks " +
                "it proves read a recording, whatever the topology, and run on the plain standalone server.");
        }

        var scope = await RedisTestScope.CreateAsync(Server);
        var multiplexer = await scope.ConnectAsync("allowAdmin=true");
        var database = multiplexer.GetDatabase(0);
        await database.ExecuteAsync("KEYS", scope.Prefix + "*");
        await database.ExecuteAsync("SET", scope.Prefix + "{_shared}{default}:unexpected", "1");
        await database.ExecuteAsync("SET", "outside-the-prefix-" + scope.Stem, "1", "NX", "PX", "60000");
        await database.ExecuteAsync("EVAL", "return redis.call('GET', KEYS[1] .. 'x')", "1", scope.Prefix + "{_shared}{default}:a", "1");

        var failure = await FluentActions.Awaiting(() => scope.DisposeAsync().AsTask()).Should().ThrowAsync<InvalidOperationException>();

        failure.Which.Message.Should().Contain("TECH-55: the store never uses KEYS")
            .And.Contain("TECH-54: SET is sent only with NX and PX")
            .And.Contain($"TECH-68: the key outside-the-prefix-{scope.Stem} does not start with the store's prefix")
            .And.Contain("TECH-59: no TIME was sent on the connection before the script call")
            .And.Contain("TECH-61: EVAL sends a script's source only after an EVALSHA")
            .And.Contain($"TECH-58: the script touched {scope.Prefix}{{_shared}}{{default}}:ax, which is not in its KEYS")
            .And.Contain($"TECH-56: the key {scope.Prefix}{{_shared}}{{default}}:unexpected matches no pattern of docs/redis-key-layout.md");
        (await scope.KeysAsync()).Should().BeEmpty("the scope removes its keys even when the checks fail");
        await Server.AdminDatabase.KeyDeleteAsync("outside-the-prefix-" + scope.Stem);
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    public async Task CommandsOfTheTestsOwnAdminConnection_AreNotCheckedAsTheStores()
    {
        await Server.AdminDatabase.ExecuteAsync("SET", Scope.Prefix + "{_shared}{default}:job:1", "not a hash");
        await Server.AdminDatabase.KeyDeleteAsync(Scope.Prefix + "{_shared}{default}:job:1");
        await Server.AdminServer.ExecuteAsync("CLIENT", "LIST");

        (await Scope.RecordedAsync()).Should().BeEmpty();
        (await Scope.ViolationsAsync()).Should().BeEmpty();
    }

    private string Shape(MonitorLine line) =>
        (line.IsLua ? "lua " : "") + string.Join(' ', [line.Command, .. RecordingChecks.KeysOf(line).Select(k => k.Replace(Scope.Prefix, "P", StringComparison.Ordinal))]);
}
