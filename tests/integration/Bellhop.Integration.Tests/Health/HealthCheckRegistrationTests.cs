using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Health;

/// <summary>A startup step that holds the node in Starting until the test lets it go.</summary>
internal sealed class HeldStep : INodeStartupStep
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NodeStartupStage Stage => NodeStartupStage.ReadsStoredData;

    public Task Entered => _entered.Task;

    public void Release() => _release.TrySetResult();

    public async Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        _entered.TrySetResult();
        await _release.Task.WaitAsync(ct);
    }
}

/// <summary>
/// AddBellhopHealthCheck on a host without ASP.NET Core: the health check service runs the check, and each run moves
/// the node's health on from Unhealthy through Degraded to Healthy.
/// </summary>
public sealed class HealthCheckRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "REQ-50")]
    [Trait("Req", "REQ-35")]
    [Trait("Req", "REQ-58")]
    [Trait("Req", "REQ-49")]
    public async Task WorkerNode_ReportsUnhealthyBeforeItStarts_ThenDegraded_ThenHealthyOnTheThirdPassingRun()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true, configure: b => b.AddHealthCheck());

        var before = await node.CheckHealthAsync();
        await node.Host.StartAsync(Ct);
        await node.FirstHeartbeatAsync();
        var statuses = await node.CheckHealthAsync(4);

        before.Status.Should().Be(HealthStatus.Unhealthy);
        before.Description.Should().Contain("has not started");
        statuses.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy, HealthStatus.Healthy);
        var entry = await node.CheckHealthAsync();
        entry.Status.Should().Be(HealthStatus.Healthy);
        entry.Exception.Should().BeNull();
        entry.Tags.Should().BeEmpty("the registration has no tags unless given");
        entry.Description.Should().Contain("every check passed");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "REQ-35")]
    public async Task ClientOnlyNode_ReportsHealthyToo()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new ManualClock(JobNode.Start)), configure: b => b.AddHealthCheck());

        var statuses = await node.CheckHealthAsync(3);

        statuses.Should().Equal(HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy);
    }

    [Fact]
    [Trait("Req", "REQ-31")]
    [Trait("Req", "REQ-35")]
    [Trait("Req", "REQ-58")]
    public async Task NodeThatIsStillStarting_ReportsUnhealthy_WithoutProbingTheStore_AndRecoversOnceRunning()
    {
        var step = new HeldStep();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = JobNode.Create(store, configure: b =>
        {
            b.AddHealthCheck();
            b.Services.AddSingleton<INodeStartupStep>(step);
        });
        var starting = node.Host.StartAsync(Ct);
        await step.Entered.WaitAsync(Ct);
        store.ClockFailure = new IOException("must not be called while starting");

        var whileStarting = await node.CheckHealthAsync(2);
        var description = (await node.CheckHealthAsync()).Description;
        store.ClockFailure = null;
        step.Release();
        await starting;
        var running = await node.CheckHealthAsync();

        whileStarting.Should().Equal(HealthStatus.Unhealthy, HealthStatus.Unhealthy);
        description.Should().Contain("starting");
        running.Status.Should().Be(HealthStatus.Degraded, "an Unhealthy node recovers through Degraded");
        node.Logged("HealthCheckStoreFailed").Should().BeEmpty("the store is not probed while the node starts");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "REQ-31")]
    public async Task NodeThatFailedToStart_OrHasStopped_ReportsUnhealthy()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { Schema = new StoreSchema(2, 1) };
        await using var failed = JobNode.Create(store, configure: b => b.AddHealthCheck());
        await FluentActions.Awaiting(() => failed.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();
        var stopped = await JobNode.StartAsync(new InMemoryJobStore(new ManualClock(JobNode.Start)), configure: b => b.AddHealthCheck());
        await stopped.CheckHealthAsync(3);
        await stopped.Host.StopAsync(Ct);

        var afterFailure = await failed.CheckHealthAsync();
        var afterStop = await stopped.CheckHealthAsync();
        await stopped.DisposeAsync();

        afterFailure.Status.Should().Be(HealthStatus.Unhealthy);
        afterFailure.Description.Should().Contain("failed to start");
        afterStop.Status.Should().Be(HealthStatus.Unhealthy);
        afterStop.Description.Should().Contain("stopped");
    }

    [Theory]
    [Trait("Req", "TECH-101")]
    [InlineData(0)]
    [InlineData(-5)]
    public void Timeout_ThatIsNotPositive_IsRejected(int milliseconds)
    {
        var builder = new ServiceCollection().AddHealthChecks();

        FluentActions.Invoking(() => builder.AddBellhopHealthCheck(timeout: TimeSpan.FromMilliseconds(milliseconds)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("timeout");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    public async Task NameAndTags_AreThoseGiven_TheCheckKeepsTheTimeout_AndTheTagsFilterTheCheck()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            configure: b => b.Services.AddHealthChecks().AddBellhopHealthCheck("jobs", ["ready"], TimeSpan.FromSeconds(5)));
        var service = node.Host.Services.GetRequiredService<HealthCheckService>();

        var registration = node.Host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Should().ContainSingle().Subject;
        var liveness = await service.CheckHealthAsync(r => r.Tags.Contains("live"), Ct);
        var readiness = await service.CheckHealthAsync(r => r.Tags.Contains("ready"), Ct);

        (registration.Name, registration.FailureStatus).Should().Be(("jobs", HealthStatus.Unhealthy));
        registration.Timeout.Should().Be(Timeout.InfiniteTimeSpan, "the check keeps the timeout itself, so it can tell a timeout from a cancelled probe");
        registration.Tags.Should().Equal("ready");
        liveness.Entries.Should().BeEmpty();
        readiness.Entries.Should().ContainKey("jobs").WhoseValue.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "REQ-35")]
    public async Task TwoRegistrations_ShareTheNodesHealth_SoEachRunOfEitherCounts()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            configure: b => b.Services.AddHealthChecks().AddBellhopHealthCheck("a").AddBellhopHealthCheck("b"));
        var service = node.Host.Services.GetRequiredService<HealthCheckService>();

        var first = await service.CheckHealthAsync(Ct);
        var second = await service.CheckHealthAsync(Ct);

        first.Entries.Values.Select(e => e.Status).Should().AllBeEquivalentTo(HealthStatus.Degraded);
        second.Entries.Values.Select(e => e.Status).Should().AllBeEquivalentTo(HealthStatus.Healthy, "four runs in a row passed between the two registrations");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    public async Task HealthCheckWithoutAddBellhop_ReportsUnhealthy_SayingToCallAddBellhop()
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddHealthChecks().AddBellhopHealthCheck();
        using var host = builder.Build();

        var entry = (await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(Ct)).Entries[HealthTesting.Name];

        entry.Status.Should().Be(HealthStatus.Unhealthy);
        entry.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("AddBellhop(");
        entry.Description.Should().Contain("call services.AddBellhop(...)");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    public void InvalidArguments_AreRejected()
    {
        var builder = new ServiceCollection().AddHealthChecks();

        FluentActions.Invoking(() => BellhopHealthChecksBuilderExtensions.AddBellhopHealthCheck(null!))
            .Should().Throw<ArgumentNullException>().WithParameterName("builder");
        FluentActions.Invoking(() => builder.AddBellhopHealthCheck(null!)).Should().Throw<ArgumentNullException>().WithParameterName("name");
        FluentActions.Invoking(() => builder.AddBellhopHealthCheck(" ")).Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    public void CoreHealthCheck_IsBuiltOnTheHealthChecksPackage_WithNoAspNetCoreReference()
    {
        var core = typeof(IJob).Assembly;

        core.GetReferencedAssemblies().Select(a => a.Name).Should().Contain("Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions")
            .And.NotContain(name => name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        typeof(BellhopHealthChecksBuilderExtensions).GetMethod(nameof(BellhopHealthChecksBuilderExtensions.AddBellhopHealthCheck))!
            .GetParameters()[0].ParameterType.Should().Be<IHealthChecksBuilder>();
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "NFR-51")]
    public async Task StatusChanges_AreLoggedOnceEach_WorseAtWarning_BetterAtInformation()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck());

        await node.BecomeHealthyAsync();
        await node.CheckHealthAsync();
        store.Schema = new StoreSchema(3, 1);
        await node.CheckHealthAsync(2);

        var improved = node.Logged("NodeHealthImproved");
        improved.Select(e => (e.EventId.Id, e.Level)).Should().Equal((1021, LogLevel.Information), (1021, LogLevel.Information));
        improved[0].Message.Should().Contain("Degraded").And.Contain("Unhealthy");
        improved[1].Message.Should().Contain("Healthy, after Degraded");
        var worsened = node.Logged("NodeHealthWorsened").Should().ContainSingle("the second Unhealthy run changed nothing").Subject;
        (worsened.EventId.Id, worsened.Level).Should().Be((1020, LogLevel.Warning));
        worsened.Message.Should().Contain("Unhealthy, after Healthy").And.Contain("schema is version 3");
    }

    [Fact]
    [Trait("Req", "TECH-101")]
    [Trait("Req", "REQ-35")]
    public async Task PassingRunsAtTheSameTime_EachCount_AndNoneIsLost()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            configure: b => b.AddHealthCheck(),
            configuration: new Dictionary<string, string?> { ["Bellhop:HealthyAfterPasses"] = "20" });
        var statuses = new ConcurrentQueue<HealthStatus>();

        await Parallel.ForAsync(0, 19, Ct, async (_, _) => statuses.Enqueue((await node.CheckHealthAsync()).Status));
        var twentieth = await node.CheckHealthAsync();

        statuses.Should().AllBeEquivalentTo(HealthStatus.Degraded);
        twentieth.Status.Should().Be(HealthStatus.Healthy, "19 runs at once and this one make 20 passing runs");
    }
}
