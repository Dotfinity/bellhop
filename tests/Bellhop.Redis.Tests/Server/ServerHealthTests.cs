using System.Globalization;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// What the store reads about the server on each health-check run: the persistence mode, used_memory and maxmemory, and
/// a reason for Degraded only while used_memory is above <see cref="RedisStoreOptions.MemoryDegradedShare"/> of a set
/// maxmemory. The exact values come from the suite's server with INFO's memory fields rewritten on the way.
/// </summary>
public sealed class ServerHealthTests(RedisServer server) : RedisTest(server)
{
    // Its tests check that nothing but what they name is written, and none claims.
    protected override bool SeedsGeneration => false;

    [Theory]
    [Trait("Req", "REQ-519")]
    [Trait("Req", "REQ-520")]
    [Trait("Req", "REQ-506")]
    [InlineData(800L, 1000L, null, false)]
    [InlineData(801L, 1000L, null, true)]
    [InlineData(1000L, 1000L, null, true)]
    [InlineData(900L, 1000L, 0.9, false)]
    [InlineData(901L, 1000L, 0.9, true)]
    [InlineData(1000L, 1000L, 1.0, false)]
    [InlineData(1001L, 1000L, 1.0, true)]
    [InlineData(5_000_000_000L, 0L, null, false)]
    public async Task Reading_IsDegradedOnlyAboveTheShareOfASetMaxmemory(long used, long max, double? share, bool degraded)
    {
        var store = await StoreAsync(new Dictionary<string, string>
        {
            ["used_memory"] = Text(used),
            ["maxmemory"] = Text(max),
        }, share);

        var reading = await store.ReadServerAsync(Ct);

        reading.Data[RedisJobStore.UsedMemoryKey].Should().Be(used);
        reading.Data[RedisJobStore.MaxMemoryKey].Should().Be(max);
        if (degraded)
        {
            reading.Degraded.Should().Contain(Text(used)).And.Contain(Text(max)).And.Contain("RedisStoreOptions.MemoryDegradedShare");
        }
        else
        {
            reading.Degraded.Should().BeNull(max == 0 ? "a maxmemory of 0 sets no limit" : "used_memory is not above the share");
        }
    }

    [Theory]
    [Trait("Req", "REQ-506")]
    [InlineData("1", null, "aof")]
    [InlineData("0", null, "snapshot-or-none")]
    [InlineData(null, "yes", "aof")]
    [InlineData(null, "no", "snapshot-or-none")]
    [InlineData(null, null, "unknown")]
    public async Task Reading_GivesThePersistenceMode_FromInfoOrElseConfigGetAppendonly(string? aofEnabled, string? appendonly, string mode)
    {
        // A server whose INFO lacks aof_enabled is the one the store's documented ACL user is granted CONFIG GET on.
        var user = aofEnabled is null && Server.Target.Acl ? Scope.Stem + "-config-get" : null;
        if (user is not null)
        {
            await Server.SetUserAsync(user, SecretScan.CanaryPassword, [.. RedisAclGrants.DataServerRules(Server.Target.Topology), "+config|get"]);
        }

        try
        {
            var store = await StoreAsync(
                aofEnabled is null ? new Dictionary<string, string> { ["aof_enabled"] = "" } : new Dictionary<string, string> { ["aof_enabled"] = aofEnabled },
                config: appendonly,
                user: user);

            var reading = await store.ReadServerAsync(Ct);

            reading.Data[RedisJobStore.PersistenceKey].Should().Be(mode);
        }
        finally
        {
            if (user is not null)
            {
                await Server.DeleteUserAsync(user);
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-506")]
    public async Task Reading_WithoutMemoryFields_GivesThePersistenceModeAlone_AndNoReason()
    {
        var store = await StoreAsync(new Dictionary<string, string> { ["used_memory"] = "", ["maxmemory"] = "" });

        var reading = await store.ReadServerAsync(Ct);

        reading.Data.Keys.Should().Equal(RedisJobStore.PersistenceKey);
        reading.Degraded.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-506")]
    [Trait("Req", "TECH-69")]
    public async Task EachRun_SendsOneInfo_ThroughTheGate()
    {
        var store = Scope.CreateStore();
        await store.GetSchemaAsync(Ct);
        var before = (await Scope.RecordedAsync()).Count;

        await store.ReadServerAsync(Ct);
        await store.ReadServerAsync(Ct);

        RecordingChecks.Checks([.. (await Scope.RecordedAsync()).Skip(before)]).Should().Equal(["INFO", "INFO"], "INFO gives aof_enabled, so no CONFIG GET follows");
    }

    [Fact]
    [Trait("Req", "REQ-506")]
    public async Task Reading_WithACancelledToken_ThrowsBeforeAnyIo()
    {
        var store = Scope.CreateStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.ReadServerAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await Scope.RecordedAsync()).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-520")]
    [InlineData(0.0)]
    [InlineData(-0.5)]
    [InlineData(1.0001)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task MemoryDegradedShare_NotAboveZeroAndAtMostOne_FailsTheStart_NamingTheOption(double share)
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o =>
        {
            o.KeyPrefix = Scope.Prefix;
            o.MemoryDegradedShare = share;
        }).AddClient());

        var failure = await host.TryStartAsync();

        Chain(failure!).OfType<OptionsValidationException>().Should().ContainSingle()
            .Which.Message.Should().Contain("RedisStoreOptions.MemoryDegradedShare").And.Contain("above 0 and at most 1");
        (await Scope.KeysAsync()).Should().BeEmpty("the store was never used");
    }

    [Theory]
    [Trait("Req", "REQ-520")]
    [InlineData(1.0)]
    [InlineData(0.0001)]
    public void MemoryDegradedShare_AboveZeroAndAtMostOne_IsAccepted(double share)
    {
        FluentActions.Invoking(() => new RedisJobStore(
                new RedisConnection(Scope.ConnectionString()),
                new RedisStoreOptions { KeyPrefix = Scope.Prefix, MemoryDegradedShare = share },
                new FakeTimeProvider(),
                NullLoggerFactory.Instance).Dispose())
            .Should().NotThrow();
    }

    [Fact]
    [Trait("Req", "REQ-520")]
    public void MemoryDegradedShare_DefaultsToEightyPercent() => new RedisStoreOptions().MemoryDegradedShare.Should().Be(0.8);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A store over the application's multiplexer whose INFO replies carry <paramref name="fields"/> in place of the
    /// server's (an empty value removes the field), and whose CONFIG GET appendonly answers <paramref name="config"/>.
    /// </summary>
    private async Task<RedisJobStore> StoreAsync(IReadOnlyDictionary<string, string> fields, double? share = null, string? config = null, string? user = null)
    {
        var application = await Scope.ConnectAsync("allowAdmin=true" + (user is null ? "" : ",user=" + user));
        var hooked = HookedMultiplexer.Wrap(application, rewrite: (command, arguments, reply) =>
            ServerDetectionTests.IsInfo(command, arguments) ? RedisResult.Create((RedisValue)Rewrite((string)reply!, fields))
            : command.Equals("CONFIG", StringComparison.OrdinalIgnoreCase) && arguments.Count == 2 && Equals(arguments[1], "appendonly")
                ? (config is null ? RedisResult.Create(Array.Empty<RedisResult>()) : RedisResult.Create([RedisResult.Create((RedisValue)"appendonly"), RedisResult.Create((RedisValue)config)]))
            : reply);
        var options = Scope.Options();
        if (share is { } configured)
        {
            options.MemoryDegradedShare = configured;
        }

        return Scope.Own(new RedisJobStore(new RedisConnection(hooked), options, new FakeTimeProvider(), NullLoggerFactory.Instance, timeOffset: Scope.TimeOffset));
    }

    private static string Rewrite(string info, IReadOnlyDictionary<string, string> fields) =>
        string.Join("\r\n", info.Split("\r\n")
            .Select(line => line.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon && fields.TryGetValue(line[..colon], out var value)
                ? value.Length == 0 ? null : $"{line[..colon]}:{value}"
                : line)
            .Where(line => line is not null));

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
