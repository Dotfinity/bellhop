using System.Reflection;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

public sealed class HostRegistrationTests
{
    public enum Registration
    {
        Client,
        Worker,
        Alerts,
    }

    /// <summary>Every sequence of AddClient, AddWorker and AddAlerts up to three calls long, the empty one included.</summary>
    public static TheoryData<Registration[]> Combinations()
    {
        var data = new TheoryData<Registration[]>();
        var sequences = new List<Registration[]> { Array.Empty<Registration>() };
        for (var length = 1; length <= 3; length++)
        {
            sequences = sequences
                .SelectMany(s => Enum.GetValues<Registration>().Select(call => s.Append(call).ToArray()))
                .ToList();
            foreach (var sequence in sequences)
            {
                data.Add(sequence);
            }
        }

        data.Add([]);
        return data;
    }

    [Theory]
    [Trait("Req", "REQ-52")]
    [Trait("Req", "TECH-11")]
    [Trait("Req", "TECH-128")]
    [Trait("Req", "TECH-129")]
    [MemberData(nameof(Combinations))]
    public async Task EveryCombination_BuildsAndStarts_WithTheClientWorkerAndAlertsExactlyAsRegistered(Registration[] calls)
    {
        using var host = HostingTesting.Build(bellhop =>
        {
            foreach (var call in calls)
            {
                _ = call switch
                {
                    Registration.Client => bellhop.AddClient(),
                    Registration.Worker => bellhop.AddWorker(),
                    _ => bellhop.AddAlerts(),
                };
            }
        });

        await host.StartAsync(TestContext.Current.CancellationToken);

        var hasWorker = calls.Contains(Registration.Worker);
        var hasClient = hasWorker || calls.Contains(Registration.Client);
        (host.Services.GetService<IJobClient>() is not null).Should().Be(hasClient, "the client is there exactly when AddClient or AddWorker was called");
        (host.Services.GetService<BellhopWorker>() is not null).Should().Be(hasWorker, "the worker is registered exactly when AddWorker was called");
        (host.Services.GetService<NotificationDuty>() is not null).Should().Be(calls.Contains(Registration.Alerts), "the alerts are registered exactly when AddAlerts was called");
        host.WorkerIsRunning().Should().Be(hasWorker);
        host.Node().Store.Should().NotBeNull("the node started");

        await host.StopAsync(TestContext.Current.CancellationToken);
        host.WorkerIsRunning().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-52")]
    [Trait("Req", "TECH-128")]
    public void WorkerWithoutClient_StillGivesHandlersTheClient()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker());

        host.Services.GetRequiredService<IJobClient>().Should().NotBeNull();
        host.Services.GetRequiredService<IJobClient>().Should().BeSameAs(host.Services.GetRequiredService<IJobClient>());
    }

    [Fact]
    [Trait("Req", "REQ-52")]
    public async Task ClientOnly_RegistersNoWorkerAndStartsNone()
    {
        var services = new ServiceCollection().AddBellhop(bellhop => bellhop.AddClient());
        services.Should().NotContain(d => d.ServiceType == typeof(BellhopWorker));
        services.Should().NotContain(d => d.ServiceType == typeof(IConfigureOptions<BellhopWorkerOptions>));

        using var host = HostingTesting.Build(bellhop => bellhop.AddClient());
        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetService<BellhopWorker>().Should().BeNull();
        host.Services.GetRequiredService<BellhopRegistration>().HasWorker.Should().BeFalse();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "REQ-52")]
    public async Task AddBellhopAlone_BuildsAndStarts_WithNeitherClientNorWorker()
    {
        using var host = HostingTesting.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Node().Store.Should().NotBeNull();
        host.Services.GetService<IJobClient>().Should().BeNull();
        host.Services.GetService<BellhopWorker>().Should().BeNull();
        var registration = host.Services.GetRequiredService<BellhopRegistration>();
        (registration.HasClient, registration.HasWorker).Should().Be((false, false));
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "TECH-11")]
    public void AddBellhop_RegistersTheBellhopHostedService_AndAddWorkerTheWorker()
    {
        var withoutWorker = new ServiceCollection().AddBellhop();
        withoutWorker.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType)
            .Should().Equal(typeof(BellhopHostedService));
        withoutWorker.Should().NotContain(d => d.ServiceType == typeof(BellhopWorker));

        var withWorker = new ServiceCollection().AddBellhop(bellhop => bellhop.AddWorker());
        withWorker.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType)
            .Should().Equal(typeof(BellhopHostedService));
        withWorker.Should().ContainSingle(d => d.ServiceType == typeof(BellhopWorker));
    }

    [Fact]
    [Trait("Req", "TECH-11")]
    public async Task StartedHost_StartsTheBellhopHostedService_WithNoOtherCode()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker());
        host.Node().Store.Should().BeNull("nothing has started yet");

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Node().Store.Should().NotBeNull();
        host.WorkerIsRunning().Should().BeTrue();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "TECH-11")]
    [Trait("Req", "TECH-128")]
    public async Task RepeatedCalls_ConfigureOneBellhop_WithOneHostedServiceAndOneWorker()
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(bellhop => bellhop.AddWorker(w => w.Queues = ["critical", "default"]).AddClient());
        builder.Services.AddBellhop(bellhop => bellhop.AddWorker(w => w.Concurrency = 3).AddClient().AddWorker());
        builder.Services.AddBellhop();

        builder.Services.Count(d => d.ServiceType == typeof(IHostedService)).Should().Be(1);
        builder.Services.Count(d => d.ServiceType == typeof(BellhopRegistration)).Should().Be(1);
        builder.Services.Count(d => d.ServiceType == typeof(BellhopWorker)).Should().Be(1);
        builder.Services.Count(d => d.ServiceType == typeof(IJobClient)).Should().Be(1);

        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        var worker = host.Services.GetRequiredService<BellhopWorker>();
        worker.Queues.Should().Equal("critical", "default");
        worker.Options.Concurrency.Should().Be(3);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "TECH-128")]
    public void AddClient_RegistersOneClientForApplicationCode()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddClient());

        var client = host.Services.GetRequiredService<IJobClient>();

        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IJobClient>().Should().BeSameAs(client);
    }

    [Fact]
    [Trait("Req", "TECH-128")]
    public void AddWorkerWithNoArgument_UsesTheDefaultOptions_AndRegistersTheClient()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker());

        var worker = host.Services.GetRequiredService<BellhopWorker>();
        worker.Queues.Should().Equal(BellhopWorkerOptions.DefaultQueue);
        worker.Options.Concurrency.Should().BeNull("the node default applies");
        worker.Options.LongRunningLimit.Should().BeNull("there is no separate limit");
        host.Services.GetService<IJobClient>().Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "TECH-128")]
    public void AddWorkerWithOptions_UsesTheGivenQueuesInOrder_ConcurrencyAndLongRunningLimit()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(worker =>
        {
            worker.Queues = ["critical", "default", "bulk"];
            worker.Concurrency = 6;
            worker.LongRunningLimit = 2;
        }));

        var worker = host.Services.GetRequiredService<BellhopWorker>();
        worker.Queues.Should().Equal("critical", "default", "bulk");
        worker.Options.Concurrency.Should().Be(6);
        worker.Options.LongRunningLimit.Should().Be(2);
        host.Services.GetService<IJobClient>().Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "TECH-128")]
    public void GlobalOptions_HaveNoQueueConcurrencyOrLongRunningSetting()
    {
        string[] workerSettings = ["Queue", "Concurrency", "LongRunning"];

        typeof(BellhopOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Should().NotContain(p => workerSettings.Any(s => p.Name.Contains(s, StringComparison.OrdinalIgnoreCase)));
        typeof(BellhopWorkerOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)
            .Should().BeEquivalentTo(
                nameof(BellhopWorkerOptions.Queues),
                nameof(BellhopWorkerOptions.Concurrency),
                nameof(BellhopWorkerOptions.LongRunningLimit),
                nameof(BellhopWorkerOptions.QueueWeights));
    }

    [Fact]
    [Trait("Req", "TECH-128")]
    public void WorkerOptions_AreReadFromTheWorkerSection()
    {
        using var host = HostingTesting.Build(
            bellhop => bellhop.AddWorker(),
            new Dictionary<string, string?>
            {
                ["Bellhop:Worker:Queues:0"] = "emails",
                ["Bellhop:Worker:Queues:1"] = "reports",
                ["Bellhop:Worker:Concurrency"] = "4",
                ["Bellhop:Worker:LongRunningLimit"] = "1",
            });

        var worker = host.Services.GetRequiredService<BellhopWorker>();
        worker.Queues.Should().Equal("emails", "reports");
        worker.Options.Concurrency.Should().Be(4);
        worker.Options.LongRunningLimit.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-11")]
    public async Task TwoHostsInOneProcess_ShareNothing()
    {
        using var first = HostingTesting.Build(bellhop => bellhop.AddWorker(w => w.Queues = ["a"]));
        using var second = HostingTesting.Build(bellhop => bellhop.AddWorker(w => w.Queues = ["b"]));

        await first.StartAsync(TestContext.Current.CancellationToken);
        await second.StartAsync(TestContext.Current.CancellationToken);

        first.Node().Store.Should().NotBeSameAs(second.Node().Store);
        first.Services.GetRequiredService<JobRegistry>().Should().NotBeSameAs(second.Services.GetRequiredService<JobRegistry>());
        first.Services.GetRequiredService<BellhopWorker>().Queues.Should().Equal("a");
        second.Services.GetRequiredService<BellhopWorker>().Queues.Should().Equal("b");

        await first.StopAsync(TestContext.Current.CancellationToken);
        second.WorkerIsRunning().Should().BeTrue("stopping one host leaves the other running");
        await second.StopAsync(TestContext.Current.CancellationToken);
    }
}
