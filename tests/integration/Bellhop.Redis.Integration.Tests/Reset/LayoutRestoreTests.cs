using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Reset;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// A worker's record of the layout version after a flush erased it, when the restore-layout script fails: the call whose
/// reply started the reconciliation keeps its own reply, the failure is logged, the next heartbeat records the version,
/// and once one restore succeeded the node runs none more for that reconciliation.
/// </summary>
public sealed class LayoutRestoreTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";
    private const string _queue = "mail";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private readonly CapturingLoggerProvider _logs = new();
    private ILoggerFactory? _factory;

    private ILoggerFactory Factory => _factory ??= LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    [Fact]
    [Trait("Req", "REQ-508")]
    [Trait("Req", "REQ-524")]
    [Trait("Req", "TECH-130")]
    public async Task ARestoreThatFails_LeavesTheDetectingCallItsReply_AndTheNextHeartbeatRecordsTheVersion_Once()
    {
        var failing = false;
        RedisKey? storeKey = null;
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeScript: keys =>
            Volatile.Read(ref failing) && storeKey is { } watched && keys is [var only] && only == watched
                ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "The connection dropped.", null, CommandStatus.Unknown)
                : Task.CompletedTask);
        var store = Scope.CreateStore(hooked, loggerFactory: Factory);
        store.WorkerStarting();
        storeKey = store.Keys.Store;
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _queue), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        Volatile.Write(ref failing, true);

        var renewed = await store.RenewLeaseAsync(job, token, _lease, Ct);

        renewed.Should().NotBeNull("the renewal whose reply started the reconciliation stands on its own reply");
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        (await Server.AdminDatabase.HashGetAsync(store.Keys.Store, "layout")).IsNull.Should().BeTrue("the restore failed");
        var failed = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "LayoutVersionNotRestored").Which;
        (failed.EventId.Id, failed.Level).Should().Be((4326, LogLevel.Warning));
        failed.Exception.Should().BeOfType<RedisConnectionException>();

        Volatile.Write(ref failing, false);
        var heartbeat = await CallRecording.RecordAsync(Scope, () => store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct));

        CallRecording.ScriptCalls(CallRecording.Sent(heartbeat)).Should().ContainSingle(s => s == "restore-layout");
        ((int)await Server.AdminDatabase.HashGetAsync(store.Keys.Store, "layout")).Should().Be(LayoutMigrations.ExpectedVersion);

        var later = await CallRecording.RecordAsync(Scope, async () =>
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct);
            await store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], _lease), Ct);
        });

        CallRecording.ScriptCalls(CallRecording.Sent(later)).Should().NotContain("restore-layout", "the reconciliation's restore succeeded");
        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "LayoutVersionNotRestored");
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _logs.Dispose();
    }
}
