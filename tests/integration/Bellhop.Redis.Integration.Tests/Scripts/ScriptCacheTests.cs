using Bellhop.Redis.Scripts;
using Bellhop.Redis.Storage;

namespace Bellhop.Redis.Tests.Scripts;

/// <summary>
/// The store calls each script by EVALSHA, and loads it by EVAL only when the server answers NOSCRIPT: after
/// SCRIPT FLUSH the next call loads each script once with no error reaching the caller, and later calls use EVALSHA alone.
/// It runs alone, as SCRIPT FLUSH empties the cache every test shares.
/// </summary>
[Collection(ServerWideTests.Name)]
public sealed class ScriptCacheTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-61")]
    public async Task AfterScriptFlush_TheNextCallLoadsEachScriptOnce_WithNoErrorReachingTheCaller_AndLaterCallsUseEvalshaAlone()
    {
        var store = Scope.CreateStore();
        await store.MigrateAsync(Ct);
        await Server.AdminServer.ScriptFlushAsync();

        var afterFlush = await ScriptCallsDuringAsync(() => MigrateAgainAsync(store));
        var later = await ScriptCallsDuringAsync(() => MigrateAgainAsync(store));

        var (migrate, release) = (RedisScripts.MigrateLayout.Sha1, RedisScripts.ReleaseMigrationLock.Sha1);
        afterFlush.Should().Equal($"EVALSHA {migrate}", $"EVAL {migrate}", $"EVALSHA {release}", $"EVAL {release}");
        later.Should().Equal($"EVALSHA {migrate}", $"EVALSHA {release}");
    }

    [Fact]
    [Trait("Req", "TECH-61")]
    public async Task AfterScriptFlush_TheReleaseScriptAloneIsLoadedAgain_WhenItIsTheOnlyScriptACallRuns()
    {
        var store = Scope.CreateStore();
        await store.MigrateAsync(Ct);
        await Server.AdminServer.ScriptFlushAsync();

        var calls = await ScriptCallsDuringAsync(async () => (await store.MigrateAsync(Ct)).Should().BeEmpty());

        var release = RedisScripts.ReleaseMigrationLock.Sha1;
        calls.Should().Equal($"EVALSHA {release}", $"EVAL {release}");
    }

    /// <summary>Removes the layout version, so the next migration runs both scripts again.</summary>
    private async Task MigrateAgainAsync(RedisJobStore store)
    {
        await Server.AdminDatabase.KeyDeleteAsync(Scope.Prefix + "{_shared}:store");
        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(1);
    }

    /// <summary>The script calls of the scope's stores during the call, as "EVALSHA sha" or "EVAL sha-of-the-source".</summary>
    private async Task<IReadOnlyList<string>> ScriptCallsDuringAsync(Func<Task> call)
    {
        var before = (await Scope.RecordedAsync()).Count;
        await call();
        var scripts = RedisScripts.All.ToDictionary(s => s.Source, s => s.Sha1, StringComparer.Ordinal);
        return
        [
            .. RecordingChecks.WithoutDetection([.. (await Scope.RecordedAsync()).Skip(before)]).Where(l => l.Command is "EVAL" or "EVALSHA")
                .Select(l => l.Command == "EVALSHA" ? $"EVALSHA {l.Arguments[1]}" : $"EVAL {scripts[l.Arguments[1]]}"),
        ];
    }
}
