using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A store that cannot be reached when the host starts: the host's start completes, the node stays Starting and keeps
/// trying with growing waits on its own clock, claims nothing, and finishes the start once the store answers.
/// </summary>
public sealed class StoreOutageStartupTests
{
    private const string _payload = """{"To":"a","Count":1}""";

    private static readonly TimeSpan[] _schedule =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-25")]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(7, 30)]
    [InlineData(1000, 30)]
    [InlineData(int.MaxValue, 30)]
    public void RetryDelay_DoublesFromOneSecond_UpToThirtySeconds(int failedAttempts, int seconds) =>
        BellhopHostedService.RetryDelay(failedAttempts).Should().Be(TimeSpan.FromSeconds(seconds));

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-51")]
    public async Task StoreUnreachableAtStart_TheHostStartCompletes_AndTheNodeStaysStarting_WithNothingRunning()
    {
        var store = Unreachable(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true);

        node.Host.Node().State.Should().Be(NodeState.Starting, "the store has not answered yet");
        node.Host.WorkerIsRunning().Should().BeFalse("the worker starts only once the node runs");
        Stopping(node).Should().BeFalse("an outage does not stop the application");
        (store.ClaimCalls, store.HeartbeatCalls, store.PromoteCalls).Should().Be((0, 0, 0), "no worker loop has started");
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle()
            .Which.Should().Match<LogEntry>(e => e.Level == LogLevel.Warning && e.EventId.Id == 1015 && e.Exception is IOException);
        node.Logged("NodeStartFailed").Should().BeEmpty("an unreachable store is retried, not a failed start");
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>("the client reaches the store only once the node runs");
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "NFR-51")]
    public async Task StoreStaysUnreachable_TheNodeKeepsTrying_WithWaitsThatGrowToThirtySeconds_AndLogsEveryAttempt()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = Unreachable(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);

        await WaitThroughAsync(node, clock, _schedule.Length);

        clock.Waits.Take(_schedule.Length).Should().Equal(_schedule, "each failure doubles the wait, up to 30 seconds");
        store.SchemaReads.Should().Be(_schedule.Length + 1, "the first attempt and one after each wait");
        // Attempts at 0 s, 1, 3, 7, 15, 31, 61, 91 and 121 s: a warning at the first and once a minute after it.
        var warnings = node.Logged("StoreUnreachableAtStartup");
        var debug = node.Logged("StoreStillUnreachableAtStartup");
        warnings.Should().HaveCount(3).And.OnlyContain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1015 && e.Exception != null);
        debug.Should().HaveCount(6).And.OnlyContain(e => e.Level == LogLevel.Debug && e.EventId.Id == 1016 && e.Exception != null);
        node.Logs.Entries.Where(e => e.EventId.Id is 1015 or 1016).Select(e => (e.Value("FailedAttempts"), e.Value("RetryIn")))
            .Should().Equal(
                Enumerable.Range(1, _schedule.Length + 1).Select(n => ((object?)n, (object?)BellhopHostedService.RetryDelay(n))),
                "each attempt names its count and the wait before the next one");
        node.Host.Node().State.Should().Be(NodeState.Starting, "the node never gives up on the store");
        store.ClaimCalls.Should().Be(0);
        Stopping(node).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    public async Task StoreBecomesReachable_TheNodeFinishesItsStart_RunsAndClaims()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var inner = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var waiting = inner.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Enqueued);
        var store = Unreachable(inner);
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
        await WaitThroughAsync(node, clock, 3);
        var claimsWhileUnreachable = store.ClaimCalls;

        store.SchemaFailure = null;
        await node.RunUntilAsync(() => node.Host.Node().State == NodeState.Running, "the node ran", TimeSpan.FromSeconds(1));
        await node.RunUntilAsync(() => inner.Job(waiting).State == JobState.Succeeded, "the waiting job ran");

        claimsWhileUnreachable.Should().Be(0, "no job is claimed until the store is reachable");
        node.Host.WorkerIsRunning().Should().BeTrue();
        node.Logged("StoreReachedAtStartup").Should().ContainSingle()
            .Which.Should().Match<LogEntry>(e => e.Level == LogLevel.Information && e.EventId.Id == 1017);
        node.Logged("NodeRunning").Should().ContainSingle();
        node.Logged("NodeStartFailed").Should().BeEmpty();
        (await node.Client.EnqueueAsync(new PlainJob("b", 2), ct: Ct)).JobId.Should().NotBe(default(JobId), "the client reaches the store once the node runs");
    }

    [Theory]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "NFR-51")]
    [MemberData(nameof(SchemaReadFailures))]
    public async Task AnyFailureToReadTheSchemaAtStart_CountsAsUnreachable_AndIsRetried(Exception failure)
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { SchemaFailure = failure };
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);

        await WaitThroughAsync(node, clock, 1);

        node.Host.Node().State.Should().Be(NodeState.Starting, "the core cannot tell an outage from a refused login");
        store.SchemaReads.Should().Be(2, "the node tried again after its first wait");
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
        node.Logged("NodeStartFailed").Should().BeEmpty();
    }

    public static TheoryData<Exception> SchemaReadFailures() =>
    [
        new IOException("The database did not answer."),
        new TimeoutException("The connection timed out."),
        new TaskCanceledException("The driver's own timeout, not the host's token."),
        new UnauthorizedAccessException("The password was refused."),
        new InvalidOperationException("The connection pool is exhausted."),
    ];

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-56")]
    [Trait("Req", "REQ-42")]
    public async Task MigrationFailsAfterTheStoreCameBack_TheNodeReleasesTheLock_FailsAndStopsTheApplication()
    {
        using var schema = new SharedSchema(1, 2);
        schema.BeforeApply = (_, _, _) => throw new InvalidOperationException("The disk is full.");
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            SharedSchema = schema,
            SchemaFailure = new IOException("The database did not answer."),
        };
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
        schema.StateOf = _ => node.Host.Node().State;

        store.SchemaFailure = null;
        await node.RunUntilAsync(() => node.Host.Node().State != NodeState.Starting, "the node finished starting", TimeSpan.FromSeconds(1));
        await Eventually.Async(() => Stopping(node), "the node stopped the application");

        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        node.Host.WorkerIsRunning().Should().BeFalse();
        (schema.Holder, schema.Applied.Count, schema.StoredVersion).Should().Be((null, 0, 1), "the lock is free and nothing was applied");
        schema.Violations.Should().BeEmpty("the node released the lock while it was still Starting");
        node.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception!.InnerException!.Message.Should().Be("The disk is full.");
        node.Logged("StoppingApplication").Should().ContainSingle();
        store.ClaimCalls.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-24")]
    [Trait("Req", "REQ-56")]
    public async Task StoreDropsDuringTheMigration_AfterTheHostStarted_TheNodeKeepsTrying_AndTheApplicationKeepsRunning()
    {
        var outage = new IOException("The database did not answer.");
        using var schema = new SharedSchema(1, 2);
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { SharedSchema = schema, SchemaFailure = outage };
        DropOnceWhileMigrating(schema, store, outage);
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
        schema.StateOf = _ => node.Host.Node().State;

        store.SchemaFailure = null;
        await node.RunUntilAsync(() => schema.BeforeApply is null, "the store answered once and dropped during the migration", TimeSpan.FromSeconds(1));
        await Eventually.Async(
            () => node.Logged("StoreStillUnreachableAtStartup").Count > 0 || node.Host.Node().State != NodeState.Starting,
            "the node decided what the dropped store means");

        node.Host.Node().State.Should().Be(NodeState.Starting, "a store that dropped again is still an outage");
        Stopping(node).Should().BeFalse("an outage does not stop the application");
        node.Logged("NodeStartFailed").Should().BeEmpty();
        node.Logged("StoreStillUnreachableAtStartup").Should().ContainSingle()
            .Which.Exception!.InnerException.Should().BeSameAs(outage, "the failure the store gave is the one logged");

        store.SchemaFailure = null;
        await node.RunUntilAsync(() => node.Host.Node().State == NodeState.Running, "the node ran", TimeSpan.FromSeconds(1));

        schema.Applied.Should().Equal([(2, store)], "the migration was applied once, on the attempt after the outage");
        schema.Violations.Should().BeEmpty();
        node.Host.WorkerIsRunning().Should().BeTrue();
        Stopping(node).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-24")]
    public async Task StoreAnswersTheFirstReadThenDropsDuringTheMigration_TheHostStartCompletes_AndTheNodeKeepsTrying()
    {
        var outage = new IOException("The database did not answer.");
        using var schema = new SharedSchema(1, 2);
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { SharedSchema = schema };
        DropOnceWhileMigrating(schema, store, outage);

        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);

        node.Host.Node().State.Should().Be(NodeState.Starting, "the store dropped before the node could run");
        node.Logged("NodeStartFailed").Should().BeEmpty("a store that dropped is retried, not a failed start");
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle()
            .Which.Exception!.InnerException.Should().BeSameAs(outage);

        store.SchemaFailure = null;
        await node.RunUntilAsync(() => node.Host.Node().State == NodeState.Running, "the node ran", TimeSpan.FromSeconds(1));

        schema.Applied.Should().Equal([(2, store)]);
        node.Logged("StoreReachedAtStartup").Should().ContainSingle();
        Stopping(node).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    public async Task HostDisposedWithoutAStopWhileTheNodeRetries_TheNodeGivesUpTheStore()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = Unreachable(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = JobNode.Create(store, worker: true, nodeClock: clock);
        await node.Host.StartAsync(Ct);
        var service = node.Host.Node();
        await Eventually.Async(() => !clock.Waits.IsEmpty, "the node waits before its next attempt");

        node.Host.Dispose();
        await Eventually.Async(() => service.State != NodeState.Starting, "the background start ended");
        store.SchemaFailure = null;
        clock.Advance(TimeSpan.FromMinutes(1));

        service.State.Should().Be(NodeState.Stopped);
        store.SchemaReads.Should().Be(1, "no attempt is made once the host is disposed");
        store.ClaimCalls.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-43")]
    public async Task StoreAnswersWithANewerSchema_AfterTheHostStarted_TheNodeFails_AndStopsTheApplication()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = Unreachable(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);

        store.Schema = new StoreSchema(2, 1);
        store.SchemaFailure = null;
        await node.RunUntilAsync(() => node.Host.Node().State != NodeState.Starting, "the node finished starting", TimeSpan.FromSeconds(1));
        await Eventually.Async(() => Stopping(node), "the node stopped the application");

        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        node.Host.WorkerIsRunning().Should().BeFalse();
        node.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception!.Message.Should().Contain("newer than version 1");
        node.Logged("StoppingApplication").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Critical);
        store.ClaimCalls.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-43")]
    [InlineData(0, 1)]
    [InlineData(3, 3)]
    public async Task StartFailsAfterTheHostStarted_TheProcessExitCodeSaysItFailed_UnlessTheApplicationSetItsOwn(int before, int after)
    {
        Environment.ExitCode = before;
        try
        {
            var clock = new WaitRecordingClock(JobNode.Start);
            var store = Unreachable(new InMemoryJobStore(new ManualClock(JobNode.Start)));
            await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);

            store.Schema = new StoreSchema(2, 1);
            store.SchemaFailure = null;
            await node.RunUntilAsync(() => Stopping(node), "the node stopped the application", TimeSpan.FromSeconds(1));

            Environment.ExitCode.Should().Be(after, "a supervisor must not read a node that never ran as a clean exit");
        }
        finally
        {
            Environment.ExitCode = 0;
        }
    }

    [Fact]
    [Trait("Req", "REQ-25")]
    public async Task HostStopsWhileTheNodeRetries_TheNodeStops_AndNeverStartsTheWorker()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var store = Unreachable(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock);
        await using (node)
        {
            await WaitThroughAsync(node, clock, 1);

            await node.Host.StopAsync(Ct);
            store.SchemaFailure = null;
            clock.Advance(TimeSpan.FromMinutes(1));

            node.Host.Node().State.Should().Be(NodeState.Stopped);
            node.Host.WorkerIsRunning().Should().BeFalse();
            store.SchemaReads.Should().Be(2, "no attempt is made after the stop");
            store.ClaimCalls.Should().Be(0);
            node.Logged("NodeRunning").Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Req", "SCN-6")]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "REQ-31")]
    public async Task DatabaseDownAtStartup_KeepsTheHostUp_StartingAndUnhealthy_WithNoJobClaimed()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        var inner = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var waiting = inner.InsertForTest(new NewJob("PlainJob", _payload, "default"), JobState.Enqueued);
        var store = Unreachable(inner);
        await using var node = await JobNode.StartAsync(store, worker: true, nodeClock: clock, configure: b => b.AddHealthCheck());

        await WaitThroughAsync(node, clock, 4);
        var health = await node.CheckHealthAsync();

        Stopping(node).Should().BeFalse("the host is still running");
        node.Host.Node().State.Should().Be(NodeState.Starting);
        health.Status.Should().Be(HealthStatus.Unhealthy);
        health.Description.Should().Contain("starting");
        store.ClaimCalls.Should().Be(0);
        inner.Job(waiting).State.Should().Be(JobState.Enqueued, "no job was claimed");
    }

    private static ObservedStore Unreachable(InMemoryJobStore inner) =>
        new(inner) { SchemaFailure = new IOException("The database did not answer.") };

    /// <summary>Makes the store drop in the middle of the next migration and stay down until the test lets it through.</summary>
    private static void DropOnceWhileMigrating(SharedSchema schema, ObservedStore store, IOException outage) =>
        schema.BeforeApply = (_, _, _) =>
        {
            store.SchemaFailure = outage;
            schema.BeforeApply = null;
            throw outage;
        };

    private static bool Stopping(JobNode node) =>
        node.Host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;

    /// <summary>Moves the node's clock past each of its next <paramref name="waits"/> waits, once the node has started it.</summary>
    /// <remarks>
    /// The node's n-th wait follows its n-th failed attempt, so the attempts so far, not the waits seen so far, say
    /// which wait comes next: the background start may already have begun its first wait when the host's start returns.
    /// </remarks>
    private static async Task WaitThroughAsync(JobNode node, WaitRecordingClock clock, int waits)
    {
        for (var i = 0; i < waits; i++)
        {
            var attempts = node.Store.SchemaReads;
            await Eventually.Async(() => clock.Waits.Count >= attempts, "the node started its next wait");
            clock.Advance(clock.Waits.ElementAt(attempts - 1));
            await Eventually.Async(() => node.Store.SchemaReads > attempts, "the node tried the store again");
        }

        var tried = node.Store.SchemaReads;
        await Eventually.Async(() => clock.Waits.Count >= tried || node.Host.Node().State != NodeState.Starting, "the attempt was logged");
    }
}
