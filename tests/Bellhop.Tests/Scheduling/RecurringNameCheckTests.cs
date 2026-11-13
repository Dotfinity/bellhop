using Bellhop.Hosting;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A starting worker node fails when its code declares a recurring job whose name a stored runtime-defined job has. The
/// check reads only each stored job's name and origin, before the store is migrated and before anything is reconciled.
/// </summary>
public sealed class RecurringNameCheckTests
{
    private static readonly DateTimeOffset StoreNow = At(2026, 11, 10, 12, 30);

    private static readonly Release NightlyExport = new(("nightly-export", Cron.Daily(2), new PlainJob("ops", 1), null));

    [Theory]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public async Task ANodeWhoseCodeDeclaresTheNameOfAStoredRuntimeJob_FailsToStart_NamingTheJob_AndReconcilesNothing(RecurringJobState state)
    {
        var store = new InMemoryJobStore(new ManualClock(StoreNow));
        var runtime = await store.AddDirectlyAsync(Declared("nightly-export", StoreNow, "0 * * * *") with
        {
            Origin = RecurringJobOrigin.Runtime,
            State = state,
            DefinitionHash = null,
        });
        using var node = TestNode.Create(
            b => NightlyExport.Configure(b.UseStore(store).AddWorker().AddJob<PlainJob, PlainJobHandler>()),
            services: (services, events) => services.AddStepInEveryStage(events));

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Contain("\"nightly-export\"").And.Contain("already defined at runtime");
        node.Node.State.Should().Be(NodeState.StartupFailed, "the node never reaches Running");
        node.WorkerIsRunning.Should().BeFalse();
        node.Order.Should().NotContain("step Reconcile");
        (await ((IJobStore)store).GetRecurringJobsAsync(TestContext.Current.CancellationToken))
            .Should().Equal([runtime], "the runtime job is left as it is, and nothing is created");
    }

    [Fact]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-12")]
    public async Task OnAStoreAtAnOlderSchemaVersion_TheCheckReadsTheStoredJobs_AndFailsTheStartBeforeMigrating()
    {
        var runtime = Declared("nightly-export", StoreNow) with { Origin = RecurringJobOrigin.Runtime, DefinitionHash = null };
        using var node = TestNode.Create(
            b => NightlyExport.Configure(b.AddWorker().AddJob<PlainJob, PlainJobHandler>()),
            store: events => new RecordingJobStore(events, storedVersion: 1, expectedVersion: 2) { RecurringJobs = [runtime] },
            services: (services, events) => services.AddStepInEveryStage(events));

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Contain("\"nightly-export\"").And.Contain("already defined at runtime");
        node.Order.Should().Contain("store GetSchemaAsync")
            .And.NotContain("store MigrateAsync")
            .And.NotContain("store AddRecurringJobAsync")
            .And.NotContain("step Reconcile");
        node.Store!.StoredVersion.Should().Be(1, "nothing was migrated");
        node.Node.State.Should().Be(NodeState.StartupFailed);
    }

    [Fact]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-12")]
    public async Task OnAStoreWithNoBellhopSchema_TheCheckFindsNoStoredJobs_AndTheFirstStartCreatesTheDeclaredJob()
    {
        using var node = TestNode.Create(
            b => NightlyExport.Configure(b.AddWorker().AddJob<PlainJob, PlainJobHandler>()),
            storedVersion: 0,
            expectedVersion: 1,
            services: (services, events) => services.AddStepInEveryStage(events));

        await node.StartAsync();

        var order = node.Order;
        order.IndexOf("step ReadsStoredData").Should().BeLessThan(order.IndexOf("store MigrateAsync"));
        order.IndexOf("store MigrateAsync").Should().BeLessThan(order.IndexOf("store AddRecurringJobAsync"));
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-236")]
    public async Task EveryClashingName_IsNamed_AndAStoredRuntimeJobTheCodeDoesNotDeclare_IsNot()
    {
        var store = new InMemoryJobStore(new ManualClock(StoreNow));
        foreach (var name in new[] { "nightly-export", "tenant-7-export", "weekly-report" })
        {
            await store.AddDirectlyAsync(Declared(name, StoreNow) with { Origin = RecurringJobOrigin.Runtime, DefinitionHash = null });
        }

        var release = new Release(
            ("nightly-export", Cron.Daily(2), null, null),
            ("weekly-report", Cron.Weekly(), null, null),
            ("digest", Cron.Daily(6), null, null));
        using var node = TestNode.Create(b => release.Configure(b.UseStore(store).AddWorker().AddJob<PlainJob, PlainJobHandler>()));

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Contain("\"nightly-export\"").And.Contain("\"weekly-report\"")
            .And.NotContain("tenant-7-export").And.NotContain("\"digest\"");
    }

    [Fact]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-204")]
    public async Task AStoredCodeDefinedJobWithTheName_PassesTheCheck_AndTheNodeAppliesItsCodeToIt()
    {
        var store = new InMemoryJobStore(new ManualClock(StoreNow));
        await store.AddDirectlyAsync(Declared("nightly-export", StoreNow, "0 * * * *"));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: NightlyExport.Configure);

        node.Host.Node().State.Should().Be(NodeState.Running);
        (await store.RecurringAsync("nightly-export"))!.DefinitionHash.Should().Be(NightlyExport.HashOf("nightly-export"));
    }

    [Fact]
    [Trait("Req", "REQ-236")]
    public async Task ANodeWithoutTheWorker_ThatDeclaresTheName_StartsAndLeavesTheRuntimeJobAlone()
    {
        var store = new InMemoryJobStore(new ManualClock(StoreNow));
        var runtime = await store.AddDirectlyAsync(Declared("nightly-export", StoreNow) with { Origin = RecurringJobOrigin.Runtime, DefinitionHash = null });

        await using var node = await JobNode.StartAsync(store, configure: NightlyExport.Configure);

        node.Host.Node().State.Should().Be(NodeState.Running, "a node without the worker declares no recurring jobs");
        (await store.RecurringAsync("nightly-export")).Should().Be(runtime);
    }

    [Fact]
    [Trait("Req", "REQ-236")]
    public async Task WhenTheCheckCannotReadTheStoredJobs_TheStartFails_WithTheStoresFailure()
    {
        var failing = new ObservedStore(new InMemoryJobStore(new ManualClock(StoreNow)))
        {
            RecurringReadFailure = new TimeoutException("The store did not answer."),
        };
        await using var node = JobNode.Create(failing, worker: true, claims: false, configure: NightlyExport.Configure);

        await FluentActions.Awaiting(() => node.Host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<TimeoutException>();

        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
    }
}
