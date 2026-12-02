using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The store's time is the server's clock, read with one TIME per store call and passed to its scripts in ARGV[1]
/// (TECH-59), whatever the node's clock says; so a script is deterministic: run twice on the same data with the same
/// KEYS and ARGV, it makes the same writes and returns the same reply. The recording check after every test holds each
/// script call's ARGV[1] to the TIME sent before it.
/// </summary>
public sealed class ServerTimeTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-59")]
    public async Task StoreTime_FollowsTheServersClock_NotTheNodesClockSetHoursAway()
    {
        var nodeClock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(5));
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(), clock: nodeClock);
        await host.StartAsync();

        var before = await Server.ServerMicrosecondsAsync();
        var now = await host.Store.GetUtcNowAsync(Ct);
        var after = await Server.ServerMicrosecondsAsync();

        var microseconds = (now - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
        microseconds.Should().BeInRange(before - 1_000_000, after + 1_000_000, "the store reads the server's clock");
        (now - DateTimeOffset.UnixEpoch).Ticks.Should().Be(microseconds * TimeSpan.TicksPerMicrosecond, "the server's clock has microseconds");
        (nodeClock.GetUtcNow() - now).Should().BeGreaterThan(TimeSpan.FromHours(4), "the node's clock is hours away and is not read");
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    public async Task EachStoreCall_SendsAtMostOneTime_AndEveryCallThatRunsAScriptExactlyOne()
    {
        var store = Scope.CreateStore();

        (await TimesDuringAsync(() => store.MigrateAsync(Ct))).Should().Be(1, "migrating an empty prefix runs two scripts");
        (await TimesDuringAsync(() => store.MigrateAsync(Ct))).Should().Be(1, "migrating a current prefix runs the release script");
        (await TimesDuringAsync(() => store.GetUtcNowAsync(Ct))).Should().Be(1);
        (await TimesDuringAsync(() => store.GetSchemaAsync(Ct))).Should().Be(0, "reading the version runs no script");
        (await TimesDuringAsync(() => store.GetCapabilitiesAsync(Ct))).Should().Be(0);
    }

    public static TheoryData<string> ScriptCases => new(Cases.Keys);

    [Theory]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-60")]
    [MemberData(nameof(ScriptCases))]
    public async Task Script_RunTwiceOnTheSameDataWithTheSameKeysAndArgv_MakesTheSameWritesAndReturnsTheSameReply(string name)
    {
        var (script, setUp, keys, arguments, expected) = Cases[name];
        var multiplexer = await Scope.ConnectAsync();
        var database = multiplexer.GetDatabase(0);
        var now = await TimeAsync(multiplexer);
        var runs = new List<(string Reply, IReadOnlyList<string> Keys)>();
        RedisKey[] declared = [.. keys.Select(k => (RedisKey)(Scope.Prefix + k))];

        for (var run = 0; run < 2; run++)
        {
            await ClearAsync();
            await setUp(Server.AdminDatabase, Scope.Prefix);
            string reply;
            try
            {
                reply = (await script.EvaluateAsync(database, declared, now, arguments)).ToString();
            }
            catch (RedisServerException exception)
            {
                reply = "error: " + exception.Message;
            }

            runs.Add((reply, await SnapshotAsync()));
        }

        runs[0].Reply.Should().StartWith(expected);
        runs[1].Reply.Should().Be(runs[0].Reply);
        runs[1].Keys.Should().Equal(runs[0].Keys, "the second run wrote what the first did");
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    public void EveryScript_HasADeterminismCase()
    {
        Cases.Values.Select(c => c.Script.Name).Distinct().Should().BeEquivalentTo(RedisScripts.All.Select(s => s.Name));
    }

    private const string Token = "token-of-this-call";

    /// <summary>
    /// The data each script runs on, by case: the script, how the admin connection sets the data up under the prefix, the
    /// KEYS after the prefix, ARGV from ARGV[2] on, and the start of the reply.
    /// </summary>
    private static Dictionary<string, (RedisScript Script, Func<IDatabase, string, Task> SetUp, string[] Keys, RedisValue[] Arguments, string Reply)> Cases { get; } = new()
    {
        ["migrate-layout, the caller holding the lock of an empty store"] = (RedisScripts.MigrateLayout, (db, p) => Lock(db, p, Token), ["{_shared}:store", "{_shared}:migration-lock"], [Token, 0, 1], "1"),
        ["migrate-layout, a store another node migrated"] = (RedisScripts.MigrateLayout, async (db, p) =>
        {
            await Lock(db, p, Token);
            await db.HashSetAsync(p + "{_shared}:store", "layout", "1");
        }, ["{_shared}:store", "{_shared}:migration-lock"], [Token, 0, 1], "1"),
        ["migrate-layout, a lock another node took"] = (RedisScripts.MigrateLayout, (db, p) => Lock(db, p, "another-node"), ["{_shared}:store", "{_shared}:migration-lock"], [Token, 0, 1], "error: LOCKLOST"),
        ["migrate-layout, a lock that expired"] = (RedisScripts.MigrateLayout, (_, _) => Task.CompletedTask, ["{_shared}:store", "{_shared}:migration-lock"], [Token, 0, 1], "error: LOCKLOST"),
        ["release-migration-lock, the caller's lock"] = (RedisScripts.ReleaseMigrationLock, (db, p) => Lock(db, p, Token), ["{_shared}:migration-lock"], [Token], "1"),
        ["release-migration-lock, another node's lock"] = (RedisScripts.ReleaseMigrationLock, (db, p) => Lock(db, p, "another-node"), ["{_shared}:migration-lock"], [Token], "0"),
        ["release-migration-lock, no lock"] = (RedisScripts.ReleaseMigrationLock, (_, _) => Task.CompletedTask, ["{_shared}:migration-lock"], [Token], "0"),
    };

    private static Task Lock(IDatabase admin, string prefix, string token) =>
        admin.ExecuteAsync("SET", prefix + "{_shared}:migration-lock", token, "PX", "30000");

    private static async Task<long> TimeAsync(IConnectionMultiplexer multiplexer)
    {
        var parts = (RedisResult[])(await multiplexer.GetServer(multiplexer.GetEndPoints()[0]).ExecuteAsync("TIME"))!;
        return (long.Parse((string)parts[0]!, CultureInfo.InvariantCulture) * 1_000_000) + long.Parse((string)parts[1]!, CultureInfo.InvariantCulture);
    }

    private async Task<int> TimesDuringAsync(Func<Task> call)
    {
        var before = (await Scope.RecordedAsync()).Count;
        await call();
        return (await Scope.RecordedAsync()).Skip(before).Count(l => l.Command == "TIME");
    }

    private async Task ClearAsync()
    {
        foreach (var key in await Scope.KeysAsync())
        {
            await Server.AdminDatabase.KeyDeleteAsync(key);
        }
    }

    /// <summary>Every key under the prefix with its type, its whole value and whether it expires.</summary>
    private async Task<IReadOnlyList<string>> SnapshotAsync()
    {
        var admin = Server.AdminDatabase;
        var snapshot = new List<string>();
        foreach (var key in (await Scope.KeysAsync()).Order(StringComparer.Ordinal))
        {
            var type = await admin.KeyTypeAsync(key);
            var value = type switch
            {
                RedisType.String => (string?)await admin.StringGetAsync(key),
                RedisType.Hash => string.Join(',', (await admin.HashGetAllAsync(key)).OrderBy(e => (string?)e.Name, StringComparer.Ordinal).Select(e => $"{e.Name}={e.Value}")),
                RedisType.List => string.Join(',', await admin.ListRangeAsync(key)),
                RedisType.Set => string.Join(',', (await admin.SetMembersAsync(key)).Select(m => (string?)m).Order(StringComparer.Ordinal)),
                RedisType.SortedSet => string.Join(',', (await admin.SortedSetRangeByRankWithScoresAsync(key)).Select(e => $"{e.Element}:{e.Score.ToString(CultureInfo.InvariantCulture)}")),
                _ => type.ToString(),
            };
            var expires = await admin.KeyTimeToLiveAsync(key) is not null;
            snapshot.Add($"{key} {type} {value} {(expires ? "expires" : "kept")}");
        }

        return snapshot;
    }
}
