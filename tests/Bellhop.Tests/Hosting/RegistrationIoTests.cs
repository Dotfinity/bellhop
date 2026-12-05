using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Hosting;

public sealed class RegistrationIoTests
{
    /// <summary>A registration call that a random sequence can contain.</summary>
    private static readonly IReadOnlyList<Action<BellhopBuilder, Random>> _registrationCalls =
    [
        (bellhop, _) => bellhop.AddClient(),
        (bellhop, random) => bellhop.AddWorker(w => w.Concurrency = random.Next(1, 9)),
        (bellhop, random) => bellhop.Configure(o => o.PollInterval = TimeSpan.FromSeconds(random.Next(1, 60))),
        (bellhop, _) => bellhop.AddJob<PlainJob, PlainJobHandler>(),
        (bellhop, _) => bellhop.AddJobsFromAssemblyContaining<ScanFixtures.Beta.BetaJob>(),
        (bellhop, random) => bellhop.AddRecurring<PlainJob>($"recurring-{random.Next()}", Cron.Daily(random.Next(24))),
        (bellhop, random) => bellhop.ConfigureJob<PlainJob>(job => job.Priority(random.Next(10))),
    ];

    [Fact]
    [Trait("Req", "REQ-13")]
    public void RandomRegistrationSequences_ThenBuildingAndDisposing_TouchNoStore()
    {
        RandomCases.ForAll(100, random =>
        {
            var events = new ConcurrentQueue<string>();
            var host = BuildRandom(random, events);
            events.Should().BeEmpty("registering services and building the host does no I/O");

            host.Dispose();
            events.Should().BeEmpty("disposing a host that never started does no I/O either");
        });
    }

    [Fact]
    [Trait("Req", "REQ-13")]
    public async Task StartingTheHost_IsTheFirstTimeTheStoreIsTouched()
    {
        await RandomCases.ForAllAsync(50, async random =>
        {
            var events = new ConcurrentQueue<string>();
            using var host = BuildRandom(random, events);

            events.Enqueue("host start begun");
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);

            events.First().Should().Be("host start begun");
            events.Should().Contain("store created");
        });
    }

    [Fact]
    [Trait("Req", "REQ-14")]
    [Trait("Req", "REQ-57")]
    public void HostBuiltButNotStarted_AsBuildToolsBuildIt_StartsNoWorkerAndTouchesNoStore()
    {
        var events = new ConcurrentQueue<string>();
        using var host = HostingTesting.Build(bellhop => bellhop.UseStore(_ => new RecordingJobStore(events)).AddWorker());

        host.Services.GetRequiredService<BellhopWorker>().IsRunning.Should().BeFalse();
        host.Node().Store.Should().BeNull();
        events.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-14")]
    [InlineData("GetDocument.Insider")]
    [InlineData("ef")]
    public async Task BuildToolThatStartsTheHost_StartsNoWorkerAndTouchesNoStore(string tool)
    {
        var events = new ConcurrentQueue<string>();
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseStore(_ => new RecordingJobStore(events)).AddWorker());
        builder.Services.AddSingleton(new BuildTooling(tool));
        using var host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetRequiredService<BellhopWorker>().IsRunning.Should().BeFalse();
        host.Node().Store.Should().BeNull();
        events.Should().BeEmpty();
        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 1001 && e.EventId.Name == "BuildToolingDetected")
            .Which.Message.Should().Contain(tool);
        logs.Entries.Should().NotContain(e => e.EventId.Name == "NodeStarting" || e.EventId.Name == "WorkerStarted");
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [Trait("Req", "REQ-14")]
    [InlineData("GetDocument.Insider", "GetDocument.Insider")]
    [InlineData("ef", "ef")]
    [InlineData("Bellhop.Tests", null)]
    [InlineData("getdocument.insider", null)]
    [InlineData("Ef", null)]
    [InlineData(null, null)]
    public void BuildTooling_IsRecognisedByTheExactEntryAssemblyName(string? entryAssembly, string? tool) =>
        new BuildTooling(entryAssembly).Tool.Should().Be(tool);

    [Fact]
    [Trait("Req", "REQ-14")]
    public void ThisTestProcess_IsNotABuildTool() =>
        BuildTooling.FromEntryAssembly().Tool.Should().BeNull();

    private static IHost BuildRandom(Random random, ConcurrentQueue<string> events)
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(bellhop =>
        {
            var storeAt = random.Next(4);
            var calls = random.Next(6);
            for (var i = 0; i < calls; i++)
            {
                if (i == storeAt)
                {
                    bellhop.UseStore(_ => new RecordingJobStore(events));
                }

                random.Pick(_registrationCalls)(bellhop, random);
            }

            if (storeAt >= calls)
            {
                bellhop.UseStore(_ => new RecordingJobStore(events));
            }

            // Fluent calls above may target PlainJob, which must be registered for the host to start.
            bellhop.AddJob<PlainJob, PlainJobHandler>();
        });

        return builder.Build();
    }
}
