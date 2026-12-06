using Bellhop.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// The layout version is the Redis store's schema version: nodes migrate it under a lock key set with NX and an expiry
/// so of many nodes migrating at once one records it, a lock whose holder died expires, and a migration that lost its
/// lock records nothing; and the startup rules of the schema apply to it.
/// </summary>
public sealed class LayoutMigrationTests(RedisServer server) : RedisTest(server)
{
    // Its tests check that nothing but what they name is written, and none claims.
    protected override bool SeedsGeneration => false;

    private const string _migrated =
        "Bellhop migrated the store's schema from version 0 to version 1: applied 1 (records key-layout version 1, whose keys are created as they are first written)";

    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(200);

    private static readonly string[] _lockOptions = ["NX", "PX", "30000"];

    private string StoreHash => Scope.Prefix + "{_shared}:store";

    private string Lock => Scope.Prefix + "{_shared}:migration-lock";

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    public async Task StoresMigratingAnEmptyPrefixAtOnce_RecordTheLayoutVersionOnce()
    {
        var clock = new FakeTimeProvider();
        var stores = Enumerable.Range(0, 4).Select(_ => Scope.CreateStore(clock: clock)).ToList();

        var race = RaceGate.RunAsync(stores.Count, i => stores[i].MigrateAsync(Ct));
        await AdvanceUntilAsync(race, clock);
        var results = await race;

        results.Where(r => r.Count > 0).Should().ContainSingle().Which.Select(m => m.Version).Should().Equal(1);
        results.Where(r => r.Count == 0).Should().HaveCount(3, "the others found the version recorded, or waited and then found it");
        (await Server.AdminDatabase.HashGetAsync(StoreHash, "layout")).ToString().Should().Be("1");
        (await LayoutWritesAsync()).Should().Be(1, "one script wrote the layout version");
        (await Server.AdminDatabase.KeyExistsAsync(Lock)).Should().BeFalse("every node released the lock");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-42")]
    [Trait("Req", "REQ-22")]
    public async Task HostsStartingOnAnEmptyPrefixAtOnce_OneMigratesAndLogsIt_AndAllRun()
    {
        var hosts = Enumerable.Range(0, 3)
            .Select(_ => RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient()))
            .ToList();
        try
        {
            var starts = Task.WhenAll(hosts.Select(h => Task.Run(h.StartAsync, Ct)));
            while (!starts.IsCompleted)
            {
                hosts.ForEach(h => h.Clock.Advance(_poll));
                await Task.Delay(5, Ct);
            }

            await starts;

            hosts.SelectMany(h => h.Logged("SchemaMigrated")).Should().ContainSingle().Which.Message.Should().Be(_migrated + ".");
            hosts.Should().OnlyContain(h => h.Host.Node().State == NodeState.Running);
            (await LayoutWritesAsync()).Should().Be(1);
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task LockLeftByAHolderThatDied_MakesTheMigrationWait_LoggingOnce_ThenMigrateOnceItExpires()
    {
        // Held long enough that the store certainly finds it held, then made to expire as a dead holder's lock would.
        await Server.AdminDatabase.ExecuteAsync("SET", Lock, "a-node-that-died", "PX", "60000");
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).AddProvider(new SecretScanningLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        var clock = new FakeTimeProvider();
        var store = Scope.CreateStore(clock: clock, loggerFactory: factory);

        var migrate = store.MigrateAsync(Ct);
        await Eventually.Async(() => logs.Entries.Any(e => e.EventId.Id == 4300), "the store waits for the lock");
        await Polling.UntilAsync(
            async () =>
            {
                clock.Advance(_poll);
                return (await Scope.RecordedAsync()).Count(l => l.Command == "SET") >= 3;
            },
            "the store tried to take the lock again");
        migrate.IsCompleted.Should().BeFalse("the lock is held");
        (await Server.AdminDatabase.HashGetAsync(StoreHash, "layout")).IsNull.Should().BeTrue("nothing is migrated while another node holds the lock");
        await Server.AdminDatabase.ExecuteAsync("PEXPIRE", Lock, "1");
        await AdvanceUntilAsync(migrate, clock);

        (await migrate).Select(m => m.Version).Should().Equal(1);
        var waiting = logs.Entries.Should().ContainSingle(e => e.EventId.Id == 4300, "the wait is logged once, however often the store tries again").Subject;
        (waiting.EventId.Name, waiting.Level, waiting.Value("KeyPrefix")).Should().Be(("LayoutMigrationLockWaiting", LogLevel.Information, Scope.Prefix));
        var takes = (await Scope.RecordedAsync()).Where(l => l.Command == "SET").ToList();
        takes.Should().HaveCountGreaterThan(1, "the store tried again while the lock was held")
            .And.OnlyContain(l => l.Arguments.Count == 6 && l.Arguments[1] == Lock && l.Arguments.Skip(3).SequenceEqual(_lockOptions));
        (await Server.AdminDatabase.KeyExistsAsync(Lock)).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task StoresOwnLock_IsSetWithNxAndA30SecondExpiry_AndHoldsItsToken_WhileItMigrates()
    {
        (string? Value, TimeSpan? Expiry)? held = null;
        var application = await Scope.ConnectAsync();
        var store = Scope.CreateStore(HookedMultiplexer.Wrap(application, async key =>
        {
            if (key == StoreHash && held is null)
            {
                held = (await Server.AdminDatabase.StringGetAsync(Lock), await Server.AdminDatabase.KeyTimeToLiveAsync(Lock));
            }
        }));

        await store.MigrateAsync(Ct);

        held.Should().NotBeNull();
        held!.Value.Value.Should().MatchRegex("^[0-9a-f]{32}$", "the lock holds the migrating call's token");
        held.Value.Expiry.Should().BeGreaterThan(TimeSpan.FromSeconds(25)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30), "the lock is set for 30 seconds");
        (await Scope.RecordedAsync()).Where(l => l.Command == "SET").Should().ContainSingle()
            .Which.Arguments.Should().Equal("SET", Lock, held.Value.Value, "NX", "PX", "30000");
        (await Server.AdminDatabase.KeyExistsAsync(Lock)).Should().BeFalse("the store released it");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task MigrationWhoseLockWasTakenOver_RecordsNothing_FailsClearly_AndLeavesTheNewHoldersLock()
    {
        var application = await Scope.ConnectAsync();
        var store = Scope.CreateStore(HookedMultiplexer.Wrap(application, async key =>
        {
            if (key == StoreHash)
            {
                // The store's lock expired and another node took it, between the store's take and its migration.
                await Server.AdminDatabase.ExecuteAsync("SET", Lock, "another-node", "XX", "PX", "30000");
            }
        }));

        var failure = await FluentActions.Awaiting(() => store.MigrateAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        failure.Which.Message.Should().Be(
            $"The migration lock of the Bellhop keys under the prefix \"{Scope.Prefix}\" expired before this node recorded key-layout " +
            "version 1, so it recorded nothing. The next start applies the migration again.");
        failure.Which.InnerException.Should().BeOfType<RedisServerException>().Which.Message.Should().StartWith("LOCKLOST");
        (await Server.AdminDatabase.HashGetAsync(StoreHash, "layout")).IsNull.Should().BeTrue("nothing was recorded");
        (await Server.AdminDatabase.StringGetAsync(Lock)).ToString().Should().Be("another-node", "the release deletes only the store's own lock");
        (await LayoutWritesAsync()).Should().Be(0);

        await Server.AdminDatabase.KeyDeleteAsync(Lock);
        var again = Scope.CreateStore();
        (await again.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal([1], "the next start applies the migration");
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task MigrationWithACancelledToken_Throws_SendsNothing_AndLeavesNoKey()
    {
        var store = Scope.CreateStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.MigrateAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await Scope.KeysAsync()).Should().BeEmpty();
        (await Scope.RecordedAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task MigrationCancelledWhileItWaitsForTheLock_Throws_AndLeavesTheHoldersLockAlone()
    {
        await Server.AdminDatabase.ExecuteAsync("SET", Lock, "another-node", "PX", "60000");
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var store = Scope.CreateStore(loggerFactory: factory);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var migrate = store.MigrateAsync(cancel.Token);
        await Eventually.Async(() => logs.Entries.Any(e => e.EventId.Id == 4300), "the store waits for the lock");
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => migrate).Should().ThrowAsync<OperationCanceledException>();
        (await Server.AdminDatabase.StringGetAsync(Lock)).ToString().Should().Be("another-node");
        (await Server.AdminDatabase.HashGetAsync(StoreHash, "layout")).IsNull.Should().BeTrue();
        await Server.AdminDatabase.KeyDeleteAsync(Lock);
    }

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task MigrationCancelledWhileItHoldsTheLock_Throws_RecordsNothing_AndReleasesTheLock()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var held = false;
        var application = await Scope.ConnectAsync();
        var store = Scope.CreateStore(HookedMultiplexer.Wrap(application, async key =>
        {
            if (key == StoreHash)
            {
                held = await Server.AdminDatabase.KeyExistsAsync(Lock);
                await cancel.CancelAsync();
            }
        }));

        await FluentActions.Awaiting(() => store.MigrateAsync(cancel.Token)).Should().ThrowAsync<OperationCanceledException>();

        held.Should().BeTrue("the store was cancelled while it held the lock");
        (await Server.AdminDatabase.KeyExistsAsync(Lock)).Should().BeFalse("the store released its lock though it was cancelled");
        (await Server.AdminDatabase.HashGetAsync(StoreHash, "layout")).IsNull.Should().BeTrue();
    }

    [Theory]
    [Trait("Req", "TECH-126")]
    [InlineData("succeeds")]
    [InlineData("loses its lock")]
    [InlineData("is cancelled")]
    public async Task ReleaseOfTheLockThatFails_IsLogged_AndNeverHidesTheMigrationsOwnOutcome(string migration)
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).AddProvider(new SecretScanningLoggerProvider()));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var dropped = new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The test dropped the release's connection.", null, CommandStatus.Unknown);
        var application = await Scope.ConnectAsync();
        var hooked = HookedMultiplexer.Wrap(
            application,
            beforeHashGet: async key =>
            {
                if (key == StoreHash && migration == "loses its lock")
                {
                    await Server.AdminDatabase.ExecuteAsync("SET", Lock, "another-node", "XX", "PX", "30000");
                }
                else if (key == StoreHash && migration == "is cancelled")
                {
                    await cancel.CancelAsync();
                }
            },
            beforeScript: keys => keys is [var only] && only == Lock ? Task.FromException(dropped) : Task.CompletedTask);
        var store = Scope.CreateStore(hooked, loggerFactory: factory);

        var call = store.MigrateAsync(cancel.Token);

        switch (migration)
        {
            case "succeeds":
                (await call).Select(m => m.Version).Should().Equal([1], "the release's failure is not the migration's");
                break;
            case "loses its lock":
                (await FluentActions.Awaiting(() => call).Should().ThrowAsync<InvalidOperationException>())
                    .Which.InnerException.Should().BeOfType<RedisServerException>("the caller gets the migration's own failure");
                break;
            default:
                await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();
                break;
        }

        var notReleased = logs.Entries.Should().ContainSingle(e => e.EventId.Id == 4301).Subject;
        (notReleased.EventId.Name, notReleased.Level, notReleased.Value("KeyPrefix")).Should().Be(("LayoutMigrationLockNotReleased", LogLevel.Warning, Scope.Prefix));
        notReleased.Exception.Should().BeSameAs(dropped);
        (await Server.AdminDatabase.KeyTimeToLiveAsync(Lock)).Should().BeGreaterThan(TimeSpan.FromSeconds(25), "the lock is left to expire on its own");
        await Server.AdminDatabase.KeyDeleteAsync(Lock);
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "TECH-56")]
    public async Task HostWithAutoMigrateOn_OnAnEmptyPrefix_MigratesToLayoutOne_AndLogsWhatItDid()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        host.Logged("SchemaMigrated").Should().ContainSingle().Which.Message.Should().Be(_migrated + ".");
        host.Host.Node().State.Should().Be(NodeState.Running);
        var schema = await host.Store.GetSchemaAsync(Ct);
        (schema.StoredVersion, schema.ExpectedVersion, schema.MinimumVersion).Should().Be((1, 1, 1));
        (await Scope.KeysAsync()).Should().Equal(StoreHash);
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    public async Task HostWithAutoMigrateOn_OnTheCurrentLayout_MigratesNothing()
    {
        await Server.AdminDatabase.HashSetAsync(StoreHash, "layout", "1");
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        await host.StartAsync();

        host.Logged("SchemaMigrated").Should().BeEmpty();
        RecordingChecks.WithoutDetection(await Scope.RecordedAsync()).Should().NotContain(
            l => l.Command == "EVAL" || l.Command == "EVALSHA" || l.Command == "SET", "a node on the current layout takes no lock");
    }

    // Layout version 1 is the only one, so a layout more than one version older than the expected one cannot arise yet;
    // a prefix with no layout is the case there is, and a node never runs on a store with no schema.
    [Fact]
    [Trait("Req", "REQ-23")]
    public async Task HostWithAutoMigrateOff_OnAPrefixWithNoLayout_FailsTheStartPointingToMigratingByHand_AndStartsOnceTheDocumentsCommandIsRun()
    {
        var autoMigrateOff = new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = "false" };
        await using (var refused = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(), autoMigrateOff))
        {
            var failure = await refused.TryStartAsync();

            failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(
                "The store has no Bellhop schema, but this version of Bellhop needs version 1, and Bellhop:AutoMigrate is false. " +
                "Apply the migration script from docs/redis-key-layout.md, under \"Migrating by hand\", then restart; or set " +
                "Bellhop:AutoMigrate to true to migrate at startup.");
            refused.Host.Node().State.Should().Be(NodeState.StartupFailed);
            (await Scope.KeysAsync()).Should().BeEmpty("a node that may not migrate writes nothing");
        }

        // The document's command for layout version 1, with this store's prefix in place of bellhop:.
        var command = File.ReadAllLines(RepositoryFiles.KeyLayoutDocument).Single(l => l.StartsWith("| 1 |", StringComparison.Ordinal)).Split('`')[1];
        command.Should().Be("HSET bellhop:{_shared}:store layout 1");
        var parts = command.Replace("bellhop:", Scope.Prefix, StringComparison.Ordinal).Split(' ');
        await Server.AdminDatabase.ExecuteAsync(parts[0], [.. parts.Skip(1)]);
        await using var started = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(), autoMigrateOff);

        (await started.TryStartAsync()).Should().BeNull();
        started.Host.Node().State.Should().Be(NodeState.Running);
    }

    [Theory]
    [Trait("Req", "REQ-43")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostOnALayoutNewerThanItKnows_FailsTheStart_NamingBothVersionsAndThatTheLibraryIsOlder(bool autoMigrate)
    {
        await Server.AdminDatabase.HashSetAsync(StoreHash, "layout", "2");
        await using var host = RedisHost.Create(
            b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(),
            new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = autoMigrate ? "true" : "false" });

        var failure = await host.TryStartAsync();

        failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().StartWith(
            "The store's schema is version 2, newer than version 1, which this version of Bellhop expects: the library is older than the schema.");
        host.Host.Node().State.Should().Be(NodeState.StartupFailed);
        (await Server.AdminDatabase.HashGetAsync(StoreHash, "layout")).ToString().Should().Be("2", "an older node changes nothing");
        (await Scope.KeysAsync()).Should().Equal(StoreHash);
    }

    [Theory]
    [Trait("Req", "TECH-56")]
    [InlineData("one")]
    [InlineData("-1")]
    [InlineData("1.0")]
    [InlineData("")]
    public async Task LayoutFieldThatIsNotAVersion_FailsTheRead_NamingTheHashAndHowToSetIt(string value)
    {
        await Server.AdminDatabase.HashSetAsync(StoreHash, "layout", value);
        var store = Scope.CreateStore();

        var failure = await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        failure.Which.Message.Should().Be(
            $"The field layout of the Redis hash {StoreHash} holds \"{value}\", which is not a key-layout version. Set it to the " +
            $"layout version the keys under the prefix \"{Scope.Prefix}\" follow, as docs/redis-key-layout.md, under \"Migrating by hand\" says.");
    }

    /// <summary>How many times a script of the scope's stores wrote the layout field.</summary>
    private async Task<int> LayoutWritesAsync() =>
        (await Scope.RecordedAsync()).Count(l => l.IsLua && l.Command == "HSET" && l.Arguments[1] == StoreHash && l.Arguments[2] == "layout");

    /// <summary>Moves the clock on by the lock's poll until the task ends, so a store waiting for the lock tries again.</summary>
    private static async Task AdvanceUntilAsync(Task task, FakeTimeProvider clock)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            clock.Advance(_poll);
            await Task.Delay(5, Ct);
        }
    }
}
