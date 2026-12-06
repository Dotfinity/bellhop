using Bellhop.Nodes;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// A worker store detecting a flush across its connection's life, with every key under the test's prefix deleted as
/// FLUSHALL would delete them: after a reconnection the first read still reports it; a reconnection while Reconciling
/// makes the store Connecting, and the next read joins the value again and restarts the wait; a worker that joins the
/// value of a detector that stopped clears it after its own wait; and while reconciling, heartbeats write the node's
/// registration and its namespace in the register again, and a heartbeat whose marker duty fails stands and leaves the
/// duty to the next call. Real time, with LeaseDuration lowered to one second.
/// </summary>
public sealed class ResetDetectionTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";

    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(1);
    private static readonly long _leaseMicroseconds = RedisText.Microseconds(_leaseDuration);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-529")]
    public async Task AFlushWhileTheConnectionWasDown_IsReportedAtTheFirstReadAfterTheReconnection()
    {
        using var factory = Factory();
        var (store, name) = Worker(factory);
        await IdleClaimAsync(store);
        var seen = store.Generation.LastSeen!.Value;

        await Reconnections.KillAndReconnectAsync(Server.AdminServer, name, await store.Connection.GetMultiplexerAsync(Ct));
        store.Readiness.State.Should().Be(RedisStoreState.Connecting);
        await Scope.FlushAsync();
        await Reconnections.UntilAnsweredAsync(store);
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        await IdleClaimAsync(store);

        var reset = _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle("the node saw a marker since it started").Which;
        reset.Value("LastSeen").Should().Be(seen);
        (await Scope.GenerationAsync()).IsFlagged.Should().BeTrue();
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        _logs.Entries.Where(e => e.EventId.Name == "ServerDetected").Should().HaveCount(2, "one check per connection");
    }

    [Fact]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-503")]
    [Trait("Req", "REQ-504")]
    [Trait("Req", "LIV-500")]
    public async Task AReconnectionWhileReconciling_MakesTheStoreConnecting_AndTheNextReadJoinsAgain_RestartingTheWait()
    {
        using var factory = Factory();
        var (store, name) = Worker(factory);
        await IdleClaimAsync(store);
        await Scope.RemoveGenerationAsync();
        await IdleClaimAsync(store);
        var reset = await Scope.GenerationAsync();
        var stale = store.ReseedPassStarting();
        store.Reseeded(stale);
        var warnings = ServerWarnings().Count;

        await Reconnections.KillAndReconnectAsync(Server.AdminServer, name, await store.Connection.GetMultiplexerAsync(Ct));
        store.Readiness.State.Should().Be(RedisStoreState.Connecting, "a lost connection marks the store connecting, also from Reconciling");
        await Reconnections.UntilAnsweredAsync(store);
        var rejoinedAt = (await GenerationCallsAsync(store)).Should().ContainSingle().Which.Time;
        var joined = _logs.Entries.Where(e => e.EventId.Name == "StoreReconciliationJoined").Should().ContainSingle().Which;
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        store.Reseeded(stale);
        await UntilServerTimeAsync(rejoinedAt + _leaseMicroseconds);
        await IdleClaimAsync(store);
        var notReseeded = store.Readiness.State;
        store.Reseeded(store.ReseedPassStarting());
        var clearedAt = await ClearedAtAsync(store);

        joined.Value("Marker").Should().Be(reset.Marker);
        notReseeded.Should().Be(RedisStoreState.Reconciling, "the pass stamped before the rejoin re-seeded nothing of it");
        (await Scope.GenerationAsync()).Should().Be(reset with { Reconciling = null });
        clearedAt.Should().BeGreaterThanOrEqualTo(rejoinedAt + _leaseMicroseconds, "the wait counts from the rejoin");
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle("the rejoin reports nothing");
        _logs.Entries.Where(e => e.EventId.Name == "ServerDetected").Should().HaveCount(2);
        ServerWarnings().Count.Should().Be(2 * warnings, "the server's warnings are logged once per connection and not when the store leaves Reconciling");
    }

    [Fact]
    [Trait("Req", "LIV-500")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-509")]
    public async Task AWorkerThatJoinsTheValueOfADetectorThatStopped_ClearsItAfterItsOwnWait()
    {
        using var factory = Factory();
        var (detector, _) = Worker(factory);
        var (other, _) = Worker(factory);
        await IdleClaimAsync(detector);
        await IdleClaimAsync(other);
        await Scope.RemoveGenerationAsync();
        await IdleClaimAsync(detector);
        var reset = await Scope.GenerationAsync();
        await detector.DisposeAsync();

        var joinedAt = (await GenerationCallsAsync(other)).Should().ContainSingle().Which.Time;
        other.Reseeded(other.ReseedPassStarting());
        var clearedAt = await ClearedAtAsync(other);

        (await Scope.GenerationAsync()).Should().Be(reset with { Reconciling = null });
        clearedAt.Should().BeGreaterThanOrEqualTo(joinedAt + _leaseMicroseconds, "it waited its own LeaseDuration from its join");
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle();
        _logs.Entries.Where(e => e.EventId.Name == "StoreReconciliationJoined").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "LIV-500")]
    public async Task WhileReconciling_EveryHeartbeatWritesTheNodesRegistration_AndItsNamespaceInTheRegister_Again()
    {
        using var factory = Factory();
        var (store, _) = Worker(factory);
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct);
        await IdleClaimAsync(store);
        await Scope.FlushAsync();
        await IdleClaimAsync(store);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);

        await store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct);

        (await store.GetNodesAsync(Ct)).Should().ContainSingle().Which.Node.Should().Be(_node);
        (await Server.AdminDatabase.SetMembersAsync(store.Keys.Namespaces)).Select(m => (string)m!).Should().Equal(StoreNamespace.Default);
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    public async Task AHeartbeatWhoseMarkerDutyFails_IsRecordedAndLogsTheFailure_AndTheNextCallRunsTheDutyAgain()
    {
        using var factory = Factory();
        var failing = false;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeScript: keys =>
            Volatile.Read(ref failing) && keys is [var generation, _] && generation == Scope.GenerationKey()
                ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown)
                : Task.CompletedTask);
        var store = Scope.Own(new RedisJobStore(
            new RedisConnection(hooked), Scope.Options(), new FakeTimeProvider(), factory, StoreNamespace.Default,
            new BellhopOptions { LeaseDuration = _leaseDuration }, Scope.TimeOffset));
        store.WorkerStarting();
        await IdleClaimAsync(store);
        await Scope.RemoveGenerationAsync();
        await IdleClaimAsync(store);
        store.Reseeded(store.ReseedPassStarting());
        Scope.PassTime(_leaseDuration);
        Volatile.Write(ref failing, true);

        await store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct);

        var failed = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "GenerationDutyFailed").Which;
        (failed.EventId.Id, failed.Level).Should().Be((4319, LogLevel.Warning));
        failed.Value("Namespace").Should().Be(StoreNamespace.Default);
        failed.Exception.Should().BeOfType<RedisConnectionException>();
        (await store.GetNodesAsync(Ct)).Should().ContainSingle().Which.Node.Should().Be(_node, "the heartbeat was recorded before the duty");
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling, "the clear did not run");

        Volatile.Write(ref failing, false);
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct);

        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "StoreReconciled");
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "GenerationDutyFailed", "the duty ran again and passed");
    }

    public void Dispose() => _logs.Dispose();

    private ILoggerFactory Factory() => LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    /// <summary>A worker store on a connection whose client name the test knows, so it can kill it.</summary>
    private (RedisJobStore Store, string Name) Worker(ILoggerFactory factory)
    {
        var connectionString = Scope.ConnectionString();
        var store = Scope.Own(new RedisJobStore(
            new RedisConnection(connectionString), Scope.Options(), new FakeTimeProvider(), factory, StoreNamespace.Default,
            new BellhopOptions { LeaseDuration = _leaseDuration }, Scope.TimeOffset));
        store.WorkerStarting();
        return (store, Reconnections.ClientName(connectionString));
    }

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], _lease), TestContext.Current.CancellationToken);

    /// <summary>One idle claim: the call time and mode of each generation script it ran, from the server's recording.</summary>
    private async Task<List<(long Time, string Mode)>> GenerationCallsAsync(RedisJobStore store)
    {
        var lines = await CallRecording.RecordAsync(Scope, () => IdleClaimAsync(store));
        return [.. CallRecording.Scripts(lines).Where(l => CallRecording.ScriptName(l) == "generation")
            .Select(l => (CallRecording.Time(l), l.Arguments[4 + int.Parse(l.Arguments[2], System.Globalization.CultureInfo.InvariantCulture)]))];
    }

    /// <summary>Claims until the store clears the flag; the call time of the clear that did.</summary>
    private async Task<long> ClearedAtAsync(RedisJobStore store)
    {
        long? cleared = null;
        await Polling.UntilAsync(async () =>
        {
            var calls = await GenerationCallsAsync(store);
            if (store.Readiness.State == RedisStoreState.Ready)
            {
                cleared = calls.Single(c => c.Mode == "clear").Time;
                return true;
            }

            await Task.Delay(50, Ct);
            return false;
        }, "the store cleared the flag");
        return cleared!.Value;
    }

    private async Task UntilServerTimeAsync(long microseconds)
    {
        while (await Server.ServerMicrosecondsAsync() < microseconds)
        {
            await Task.Delay(50, Ct);
        }
    }

    private List<int> ServerWarnings() => [.. _logs.Entries.Where(e => e.EventId.Id is 4308 or 4309 or 4310).Select(e => e.EventId.Id)];
}
