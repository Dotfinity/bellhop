using Bellhop.Hosting;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

public sealed class StartupLogTests
{
    [Theory]
    [Trait("Req", "REQ-16")]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Blue")]
    public async Task NoStoreOutsideDevelopment_WarnsOnce_BeforeRunning(string environment)
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker(), environment: environment);

        await node.StartAsync();

        var warning = node.Logged("InMemoryStoreInUse").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.EventId.Id.Should().Be(1005);
        warning.Message.Should().Contain("in-memory store").And.Contain(environment);
        node.Order.IndexOf("log InMemoryStoreInUse").Should().BeLessThan(node.Order.IndexOf("log NodeRunning"));
        node.Node.Store.Should().BeOfType<InMemoryJobStore>();

        await node.StopAsync();
        node.Logged("InMemoryStoreInUse").Should().ContainSingle("the warning is part of the start, not repeated while running");
    }

    [Theory]
    [Trait("Req", "REQ-16")]
    [InlineData("Development", "none")]
    [InlineData("Production", "UseInMemoryStore")]
    [InlineData("Production", "UseStore")]
    public async Task DevelopmentOrAConfiguredStore_DoesNotWarn(string environment, string store)
    {
        using var node = TestNode.Create(
            bellhop =>
            {
                bellhop.AddWorker();
                _ = store switch
                {
                    "UseInMemoryStore" => bellhop.UseInMemoryStore(),
                    "UseStore" => bellhop.UseStore(new InMemoryJobStore(new FakeTimeProvider())),
                    _ => bellhop,
                };
            },
            environment: environment);

        await node.StartAsync();

        node.Logged("InMemoryStoreInUse").Should().BeEmpty();
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Theory]
    [Trait("Req", "REQ-53")]
    [InlineData("AddRecurring")]
    [InlineData("attribute")]
    public async Task RecurringJobsWithoutTheWorker_WarnOnce_BeforeRunning(string declaredBy)
    {
        using var node = TestNode.Create(bellhop =>
        {
            bellhop.AddClient();
            if (declaredBy == "attribute")
            {
                bellhop.AddJob<AttributedJob, NoopHandler<AttributedJob>>();
            }
            else
            {
                bellhop.AddJob<PlainJob, PlainJobHandler>().AddRecurring<PlainJob>("digest", Cron.Daily(6));
            }
        });

        await node.StartAsync();

        var warning = node.Logged("RecurringJobsWithoutWorker").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("will not create, update or keep those recurring jobs alive");
        warning.Message.Should().Contain(declaredBy == "attribute" ? "hourly, nightly" : "digest");
        node.Order.IndexOf("log RecurringJobsWithoutWorker").Should().BeLessThan(node.Order.IndexOf("log NodeRunning"));
        await node.StopAsync();
        node.Logged("RecurringJobsWithoutWorker").Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "REQ-53")]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task WorkerRegisteredOrNoRecurringJob_DoesNotWarn(bool worker, bool recurring)
    {
        using var node = TestNode.Create(bellhop =>
        {
            _ = worker ? bellhop.AddWorker() : bellhop.AddClient();
            bellhop.AddJob<PlainJob, PlainJobHandler>();
            if (recurring)
            {
                bellhop.AddRecurring<PlainJob>("digest", Cron.Daily(6));
            }
        });

        await node.StartAsync();

        node.Logged("RecurringJobsWithoutWorker").Should().BeEmpty();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-54")]
    public async Task NothingRegistered_WarnsOnce_BeforeRunning()
    {
        using var node = TestNode.Create(environment: "Development");

        await node.StartAsync();

        var warning = node.Logged("NothingRegistered").Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.EventId.Id.Should().Be(1007);
        warning.Message.Should().StartWith("Bellhop will do nothing on this node");
        node.Order.IndexOf("log NothingRegistered").Should().BeLessThan(node.Order.IndexOf("log NodeRunning"));
        await node.StopAsync();
        node.Logged("NothingRegistered").Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "REQ-54")]
    [InlineData("client")]
    [InlineData("worker")]
    [InlineData("alerts")]
    public async Task ClientWorkerOrAlertsRegistered_DoesNotWarnThatBellhopDoesNothing(string registered)
    {
        using var node = TestNode.Create(bellhop => _ = registered switch
        {
            "client" => bellhop.AddClient(),
            "worker" => bellhop.AddWorker(),
            _ => bellhop.AddAlerts(),
        });

        await node.StartAsync();

        node.Logged("NothingRegistered").Should().BeEmpty();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    public async Task WorkerNode_LogsOneSummary_WhenItIsMarkedRunning()
    {
        using var node = TestNode.Create(
            bellhop => bellhop
                .AddWorker(w =>
                {
                    w.Queues = ["critical", "default"];
                    w.Concurrency = 6;
                })
                .AddJob<PlainJob, PlainJobHandler>()
                .AddJob<SumJob, SumJobHandler>()
                .AddJob<AttributedJob, NoopHandler<AttributedJob>>()
                .AddRecurring<PlainJob>("digest", "@every 01:00:00"),
            storedVersion: 2,
            expectedVersion: 2);

        await node.StartAsync();

        var summary = node.Logged("NodeRunning").Should().ContainSingle().Subject;
        summary.EventId.Id.Should().Be(1004);
        summary.Level.Should().Be(LogLevel.Information);
        summary.Message.Should().Be(
            "Bellhop node running.\n" +
            "  Store: RecordingJobStore, namespace default, schema version 2 (expected 2)\n" +
            "  Registered: client yes, worker yes, alerts no, dashboard no\n" +
            "  Worker: queues critical, default; concurrency 6\n" +
            "  Jobs: 3 registered\n" +
            "  Recurring: 3 declared: digest (@every 01:00:00), hourly (0 * * * *), nightly (0 3 * * *)\n" +
            "  Dashboard: not mapped");
        node.Order.IndexOf("log NodeRunning").Should().BeGreaterThan(node.Order.IndexOf("log WorkerStarted"));
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    [Trait("Req", "TECH-129")]
    public async Task WorkerNodeWithTheAlerts_SummaryNamesTheAlertsAndTheirRuleCount()
    {
        using var node = TestNode.Create(bellhop => bellhop
            .AddWorker()
            .AddAlerts(alerts => alerts
                .AddRule(new NotificationRule { Name = "dead-letters", Trigger = NotificationTrigger.DeadLettered, Channel = "ops" })
                .AddRule(new NotificationRule { Name = "nodes", Trigger = NotificationTrigger.NodeLost, Channel = "ops" })));

        await node.StartAsync();

        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should()
            .Contain("  Registered: client yes, worker yes, alerts yes (2 notification rules), dashboard no\n");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    public async Task ClientOnlyNode_SummarySaysTheWorkerIsNotRegistered()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddClient().AddJob<AttributedJob, NoopHandler<AttributedJob>>());

        await node.StartAsync();

        var summary = node.Logged("NodeRunning").Should().ContainSingle().Subject.Message;
        summary.Should().Contain("Registered: client yes, worker no, alerts no, dashboard no")
            .And.Contain("Worker: not registered")
            .And.Contain("Recurring: 2 declared: hourly (0 * * * *), nightly (0 3 * * *); not kept by this node, which has no worker");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    public async Task WorkerWithDefaults_SummaryShowsTheDefaultQueueAndConcurrency()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker());

        await node.StartAsync();

        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should()
            .Contain($"Worker: queues default; concurrency {2 * Environment.ProcessorCount} (2 × {Environment.ProcessorCount} processors)")
            .And.Contain("Jobs: 0 registered")
            .And.Contain("Recurring: none declared");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    public async Task ManyRecurringJobs_SummaryStaysOnOneScreen()
    {
        using var node = TestNode.Create(bellhop =>
        {
            bellhop.AddWorker().AddJob<PlainJob, PlainJobHandler>();
            for (var i = 0; i < 40; i++)
            {
                bellhop.AddRecurring<PlainJob>($"job-{i:D2}", Cron.Daily(i % 24));
            }
        });

        await node.StartAsync();

        var summary = node.Logged("NodeRunning").Should().ContainSingle().Subject.Message;
        summary.Split('\n').Should().HaveCount(7);
        summary.Should().Contain("40 declared: job-00 (0 0 * * *), ").And.Contain("job-09 (0 9 * * *), and 30 more");
        summary.Should().NotContain("job-10");
        await node.StopAsync();
    }

    [Theory]
    [Trait("Req", "REQ-19")]
    [InlineData("options")]
    [InlineData("schema")]
    [InlineData("check")]
    public async Task FailedStart_LogsNoSummary(string failure)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            storedVersion: failure == "schema" ? 5 : 1,
            configuration: failure == "options" ? new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "-00:00:01" } : null,
            services: (services, events) =>
            {
                if (failure == "check")
                {
                    services.AddStep(NodeStartupStage.ReadsStoredData, events, new InvalidOperationException("check failed"));
                }
            });

        await node.StartFailsAsync();

        node.Logged("NodeRunning").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-16")]
    [Trait("Req", "REQ-53")]
    [Trait("Req", "REQ-54")]
    public async Task FailedStart_LogsNoneOfTheWarnings_EvenWhenAllThreeApply()
    {
        // The in-memory default in Production, a recurring job and neither the client nor the worker.
        using var node = TestNode.Create(
            bellhop => bellhop.AddJob<PlainJob, PlainJobHandler>().AddRecurring<PlainJob>("digest", Cron.Daily(6)),
            environment: "Production",
            services: (services, events) =>
                services.AddStep(NodeStartupStage.ReadsStoredData, events, new InvalidOperationException("check failed")));

        await node.StartFailsAsync();

        node.Node.Store.Should().BeOfType<InMemoryJobStore>("the node connected to the default before the check failed");
        node.Logged("InMemoryStoreInUse").Should().BeEmpty();
        node.Logged("RecurringJobsWithoutWorker").Should().BeEmpty();
        node.Logged("NothingRegistered").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-19")]
    [Trait("Req", "NFR-41")]
    public async Task StoreWithAConnectionString_NeverAppearsInTheSummary()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events) { Description = SecretScan.CanaryConnectionString });
        await node.StartAsync();

        var summary = node.Logged("NodeRunning").Should().ContainSingle().Subject.Message;

        node.Store!.ToString().Should().Be(SecretScan.CanaryConnectionString, "the store would leak it if printed");
        SecretScan.Find(summary).Should().BeEmpty();
        summary.Should().Contain("Store: RecordingJobStore,");
        node.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0);
        await node.StopAsync();
    }
}
