using Bellhop.Hosting;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A node on a store that checks its server (<see cref="IServerStore"/>): a store that reaches its server and refuses it
/// fails the start instead of being retried as an outage, in the host's start and in the background after an outage;
/// the startup summary names the server; and the node tells the store it runs just before it marks itself running.
/// </summary>
public sealed class ServerStoreStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    public async Task RefusalFromTheSchemaRead_FailsTheHostsStart_AndIsNotRetriedAsAnOutage()
    {
        var refusal = new StoreServerRefusedException("The server cannot run scripts: start it with --lua.");
        var store = Store();
        store.Observed.SchemaFailure = refusal;
        await using var node = Create(store);

        var failure = await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        Chain(failure.Which).Should().Contain(refusal, "the refusal is the failure of the start");
        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        store.Observed.SchemaReads.Should().Be(1, "a refusal is not an outage, so the node does not read the store again");
        store.Observed.MigrateCalls.Should().Be(0, "the connection checks come before the migration");
        node.Logged("StoreUnreachableAtStartup").Should().BeEmpty();
        node.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(refusal);
        node.Logged("NodeRunning").Should().BeEmpty();
        store.NodeRunningCalls.Should().Be(0, "the node never ran");
        node.Host.WorkerIsRunning().Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [InlineData("migration")]
    [InlineData("startup check")]
    public async Task RefusalFromALaterStep_FailsTheHostsStart_WithoutAskingTheStoreWhetherItIsReachable(string step)
    {
        var refusal = new StoreServerRefusedException("The server may evict keys: set maxmemory-policy to noeviction.");
        var store = Store();
        if (step == "migration")
        {
            store.Observed.Schema = new StoreSchema(1, 2);
            store.MigrateFailure = refusal;
        }

        await using var node = Create(
            store,
            configure: b =>
            {
                if (step == "startup check")
                {
                    b.Services.AddStep(NodeStartupStage.ReadsStoredData, new(), refusal);
                }
            });

        var failure = await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        Chain(failure.Which).Should().Contain(refusal);
        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        store.Observed.SchemaReads.Should().Be(1, "a refusal reached the server, so the store is not read again to tell an outage");
        node.Logged("StoreUnreachableAtStartup").Should().BeEmpty();
        node.Logged("NodeStartFailed").Should().ContainSingle();
        store.NodeRunningCalls.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-18")]
    [InlineData("schema read")]
    [InlineData("migration")]
    public async Task StoreUnreachableAtFirst_ThenRefusingItsServer_FailsTheStart_AndStopsTheApplication(string refusedBy)
    {
        var refusal = new StoreServerRefusedException("The server cannot run scripts: start it with --lua.");
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = Store();
        store.Observed.SchemaFailure = new IOException("The server did not answer.");
        await using var node = Create(store, clock);
        await node.Host.StartAsync(Ct);
        node.Host.Node().State.Should().Be(NodeState.Starting, "the outage is retried in the background");

        if (refusedBy == "schema read")
        {
            store.Observed.SchemaFailure = refusal;
        }
        else
        {
            store.Observed.Schema = new StoreSchema(1, 2);
            store.MigrateFailure = refusal;
            store.Observed.SchemaFailure = null;
        }

        await node.RunUntilAsync(() => node.Host.Node().State != NodeState.Starting, "the node finished starting", TimeSpan.FromSeconds(1));
        await Eventually.Async(() => Stopping(node), "the node stopped the application");

        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        store.Observed.SchemaReads.Should().Be(2, "the attempt that met the refusal was the last one");
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle("only the outage was logged as one");
        node.Logged("StoreStillUnreachableAtStartup").Should().BeEmpty();
        node.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(refusal);
        node.Logged("StoppingApplication").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Critical);
        store.NodeRunningCalls.Should().Be(0);
        node.Host.WorkerIsRunning().Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "NFR-41")]
    [InlineData("Valkey 8.1.4")]
    [InlineData("pika 3.5.0 (not a recognised server family)")]
    public async Task StoreThatDescribesItsServer_TheSummaryShowsTheStoreOnThatServer(string server)
    {
        var store = Store();
        store.Described = server;
        await using var node = Create(store);

        await node.Host.StartAsync(Ct);

        var summary = node.Logged("NodeRunning").Should().ContainSingle().Subject;
        summary.EventId.Id.Should().Be(1004);
        summary.Message.Should().Contain($"  Store: ServerStore on {server}, namespace default, schema version ");
        SecretScan.Find(summary.Message).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-500")]
    public async Task StoreThatHasNotDescribedAServer_TheSummaryShowsItsTypeAlone()
    {
        var store = Store();
        await using var node = Create(store);

        await node.Host.StartAsync(Ct);

        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("  Store: ServerStore, namespace default,");
    }

    [Theory]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "REQ-505")]
    [Trait("Req", "REQ-531")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeRunning_IsCalledOnce_RightBeforeTheNodeIsMarkedRunning(bool worker)
    {
        var store = Store();
        await using var node = Create(store, worker: worker);
        (NodeState State, bool Summary)? atCall = null;
        store.OnNodeRunning = () => atCall = (node.Host.Node().State, node.Logged("NodeRunning").Count > 0);

        await node.Host.StartAsync(Ct);

        store.NodeRunningCalls.Should().Be(1);
        atCall.Should().Be((NodeState.Starting, false), "the store learns that the node runs before anything runs on it");
        node.Host.Node().State.Should().Be(NodeState.Running);
    }

    private static ServerStore Store() => new(new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))));

    private static JobNode Create(ServerStore store, WaitRecordingClock? clock = null, bool worker = false, Action<BellhopBuilder>? configure = null) =>
        JobNode.Create(store.Observed, worker: worker, nodeClock: clock, configure: configure, present: _ => store);

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }

    private static bool Stopping(JobNode node) =>
        node.Host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;
}
