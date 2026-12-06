using Bellhop.Nodes;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// A worker node's memory of the reset it detected, against a real server: the node that replaces the marker logs the
/// reset and the state it lost, once each, and remembers the reset; while it remembers it, its heartbeats write a deleted
/// record again; once it finds the reset acknowledged it forgets it and writes nothing again; a node that joined, or whose
/// detecting reply was lost, remembers nothing and writes nothing again; and a check that fails does not fail the
/// heartbeat.
/// </summary>
public sealed class ResetMemoryTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";

    private readonly CapturingLoggerProvider _logs = new();
    private ILoggerFactory? _factory;

    private ILoggerFactory Factory => _factory ??= LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    [Fact]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-507")]
    public async Task ANodeThatDetectsAReset_RemembersIt_AndLogsStoreWasResetThenTheStateItLost_OnceEach()
    {
        var store = Worker();
        await IdleClaimAsync(store);
        await Scope.FlushAsync();

        await IdleClaimAsync(store);
        await IdleClaimAsync(store);

        var marker = (await Scope.GenerationAsync()).Marker!.Value;
        store.Generation.RememberedReset.Should().Be(marker);
        var logged = _logs.Entries.Where(e => e.EventId.Id is 4315 or 4320).ToList();
        logged.Select(e => e.EventId.Name).Should().Equal(["StoreWasReset", "StoreResetStateLost"], "the lost state is logged once, right after the reset");
        var lost = logged[1];
        (lost.EventId.Id, lost.Level).Should().Be((4320, LogLevel.Error));
        lost.Value("Namespace").Should().Be(StoreNamespace.Default);
        lost.Value("ResetAt").Should().Be(RedisText.Time(marker));
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(marker));
    }

    [Fact]
    [Trait("Req", "REQ-532")]
    [Trait("Req", "REQ-523")]
    public async Task WhileTheNodeRemembersTheReset_EveryHeartbeatWritesADeletedRecordAgain_Unacknowledged()
    {
        var store = Worker();
        var reset = await DetectAsync(store);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await Scope.WriteResetAsync(ResetHash.None);

            await HeartbeatAsync(store);

            (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(reset));
        }

        store.Generation.RememberedReset.Should().Be(reset);
        _logs.Entries.Where(e => e.EventId.Name == "StoreResetRecordRestored").Should().HaveCount(2).And.AllSatisfy(e =>
        {
            (e.EventId.Id, e.Level).Should().Be((4321, LogLevel.Warning));
            e.Value("ResetAt").Should().Be(RedisText.Time(reset));
        });
    }

    [Fact]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "REQ-532")]
    public async Task OnceAcknowledged_TheNextHeartbeatForgetsTheReset_AndADeletedRecordIsNotWrittenAgain()
    {
        var store = Worker();
        var reset = await DetectAsync(store);
        var dashboard = Scope.CreateStore();
        (await dashboard.AcknowledgeResetAsync(RedisText.Time(reset), Ct)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);

        await HeartbeatAsync(store);

        store.Generation.RememberedReset.Should().BeNull();
        var forgot = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "StoreResetAcknowledged").Which;
        (forgot.EventId.Id, forgot.Level).Should().Be((4322, LogLevel.Information));
        forgot.Value("ResetAt").Should().Be(RedisText.Time(reset));

        await Scope.WriteResetAsync(ResetHash.None);
        var lines = await CallRecording.RecordAsync(Scope, () => HeartbeatAsync(store));

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().NotContain("reset-record", "the node no longer keeps the reset");
        (await Scope.ResetAsync()).Should().Be(ResetHash.None);
        _logs.Entries.Should().NotContain(e => e.EventId.Name == "StoreResetRecordRestored");
    }

    [Fact]
    [Trait("Req", "REQ-532")]
    [Trait("Req", "REQ-530")]
    public async Task ANodeThatJoinedAnotherNodesReset_WritesADeletedRecordNotAgain()
    {
        var detector = Worker();
        var joiner = Worker();
        await IdleClaimAsync(detector);
        await IdleClaimAsync(joiner);
        await Scope.FlushAsync();
        await IdleClaimAsync(detector);
        await IdleClaimAsync(joiner);
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "StoreReconciliationJoined");
        await Scope.WriteResetAsync(ResetHash.None);

        await HeartbeatAsync(joiner);

        joiner.Generation.RememberedReset.Should().BeNull();
        (await Scope.ResetAsync()).Should().Be(ResetHash.None, "only a node that remembers the reset writes its record again");
    }

    [Fact]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-532")]
    [Trait("Req", "TECH-130")]
    public async Task ANodeWhoseDetectingReplyWasLost_LogsAndRemembersNothing_TheRecordStands_AndADeletedRecordIsNotWrittenAgain()
    {
        var losing = false;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), afterScript: keys =>
            Volatile.Read(ref losing) && keys is [var generation, _] && generation == Scope.GenerationKey()
                ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown)
                : Task.CompletedTask);
        var store = Scope.Own(new RedisJobStore(
            new RedisConnection(hooked), Scope.Options(), new FakeTimeProvider(), Factory, StoreNamespace.Default, timeOffset: Scope.TimeOffset));
        store.WorkerStarting();
        await IdleClaimAsync(store);
        await Scope.FlushAsync();
        Volatile.Write(ref losing, true);

        await FluentActions.Awaiting(() => IdleClaimAsync(store)).Should().ThrowAsync<RedisConnectionException>();

        Volatile.Write(ref losing, false);
        var marker = await Scope.GenerationAsync();
        marker.IsFlagged.Should().BeTrue("the script ran");
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(marker.Marker!.Value), "the record was written with the replacement");
        store.Generation.RememberedReset.Should().BeNull();
        _logs.Entries.Where(e => e.EventId.Id is 4315 or 4320).Should().BeEmpty("neither ERROR line was logged");

        await Scope.WriteResetAsync(ResetHash.None);
        await HeartbeatAsync(store);

        (await Scope.ResetAsync()).Should().Be(ResetHash.None);
    }

    [Fact]
    [Trait("Req", "REQ-532")]
    public async Task ACheckThatFails_IsLoggedAsADutyFailure_TheHeartbeatStands_AndTheNextHeartbeatChecksAgain()
    {
        var failing = false;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeScript: keys =>
            Volatile.Read(ref failing) && keys is [var only] && only == Scope.ResetKey()
                ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown)
                : Task.CompletedTask);
        var store = Scope.Own(new RedisJobStore(
            new RedisConnection(hooked), Scope.Options(), new FakeTimeProvider(), Factory, StoreNamespace.Default, timeOffset: Scope.TimeOffset));
        store.WorkerStarting();
        var reset = await DetectAsync(store);
        await Scope.WriteResetAsync(ResetHash.None);
        Volatile.Write(ref failing, true);

        await HeartbeatAsync(store);

        var failed = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "GenerationDutyFailed").Which;
        (failed.EventId.Id, failed.Level).Should().Be((4319, LogLevel.Warning));
        failed.Exception.Should().BeOfType<RedisConnectionException>();
        (await store.GetNodesAsync(Ct)).Should().ContainSingle().Which.Node.Should().Be(_node, "the heartbeat was recorded before the check");
        (await Scope.ResetAsync()).Should().Be(ResetHash.None);
        store.Generation.RememberedReset.Should().Be(reset, "a failed check forgets nothing");

        Volatile.Write(ref failing, false);
        await HeartbeatAsync(store);

        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(reset));
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "GenerationDutyFailed");
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _logs.Dispose();
    }

    private RedisJobStore Worker()
    {
        var store = Scope.CreateStore(loggerFactory: Factory);
        store.WorkerStarting();
        return store;
    }

    /// <summary>Lets the worker see the marker, flushes, and lets it detect the reset; returns the reset it remembers.</summary>
    private async Task<long> DetectAsync(RedisJobStore store)
    {
        await IdleClaimAsync(store);
        await Scope.FlushAsync();
        await IdleClaimAsync(store);
        return store.Generation.RememberedReset!.Value;
    }

    private static Task HeartbeatAsync(RedisJobStore store) =>
        store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), TestContext.Current.CancellationToken);

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], TimeSpan.FromMinutes(5)), TestContext.Current.CancellationToken);
}
