using Bellhop.Hosting;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

public sealed class StartupSequenceTests
{
    private static readonly string[] _writes = ["store MigrateAsync", "step Reconcile"];

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    public async Task ValidStart_RunsEveryStepInTheFixedOrder_ThenRuns()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().AddJob<PlainJob, PlainJobHandler>(),
            storedVersion: 1,
            expectedVersion: 2,
            services: (services, events) => services.AddStepInEveryStage(events));

        await node.StartAsync();

        node.Order.Should().Equal(
            "options validated",
            "step NeedsNoStore",
            "store created",
            "store GetSchemaAsync",
            "step ReadsStoredData",
            "store MigrateAsync",
            "log SchemaMigrated",
            "store GetSchemaAsync",
            "step Reconcile",
            "log WorkerStarted",
            "log NodeRunning");
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-9")]
    public async Task InvalidOption_FailsBeforeTheNodeConnects()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            storedVersion: 1,
            configuration: new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "-00:00:05" },
            services: (services, events) => services.AddStepInEveryStage(events));

        await node.StartFailsAsync();

        node.Order.Should().NotContain(e => e.StartsWith("store ", StringComparison.Ordinal) || e.StartsWith("step ", StringComparison.Ordinal));
        node.Store.Should().BeNull("the node never connected");
        node.Node.State.Should().Be(NodeState.NotStarted, "the host validates options before it starts the node");
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    public async Task CheckThatNeedsNoStoreFails_NodeNeverConnects()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            storedVersion: 1,
            services: (services, events) =>
            {
                services.AddStep(NodeStartupStage.NeedsNoStore, events, new InvalidOperationException("The dashboard is misconfigured."));
                services.AddStep(NodeStartupStage.ReadsStoredData, events);
            });

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Be("The dashboard is misconfigured.");
        node.Order.Should().Equal("options validated", "step NeedsNoStore", "log NodeStartFailed");
        node.Store.Should().BeNull();
        node.Node.State.Should().Be(NodeState.StartupFailed);
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    public async Task JobRegistrationProblem_IsACheckThatNeedsNoStore()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.ConfigureJob<PlainJob>(job => job.Priority(1)),
            storedVersion: 1,
            services: (services, events) => services.AddStepInEveryStage(events));

        await node.StartFailsAsync();

        node.Order.Should().Equal("options validated", "log NodeStartFailed");
    }

    public static TheoryData<string, int, bool, string?> FailingChecksAfterConnecting() => new()
    {
        { "schema newer, AutoMigrate on", 3, true, null },
        { "schema newer, AutoMigrate off", 3, false, null },
        { "schema too old, AutoMigrate off", 0, false, null },
        { "check that reads stored data fails, migration due", 1, true, nameof(NodeStartupStage.ReadsStoredData) },
        { "check that reads stored data fails, schema current", 2, true, nameof(NodeStartupStage.ReadsStoredData) },
    };

    [Theory]
    [Trait("Req", "REQ-12")]
    [MemberData(nameof(FailingChecksAfterConnecting))]
    public async Task CheckFailsAfterConnecting_NothingIsMigratedOrReconciled(string description, int storedVersion, bool autoMigrate, string? failingStage)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().Configure(o => o.AutoMigrate = autoMigrate),
            storedVersion: storedVersion,
            expectedVersion: 2,
            services: (services, events) =>
            {
                foreach (var stage in Enum.GetValues<NodeStartupStage>())
                {
                    services.AddStep(stage, events, stage.ToString() == failingStage ? new InvalidOperationException("check failed") : null);
                }
            });

        await node.StartFailsAsync();

        node.Order.Should().NotContain(_writes, description);
        node.Store!.StoredVersion.Should().Be(storedVersion, "the store's schema is unchanged");
        node.Store.Applied.Should().BeEmpty();
        node.IsRunning.Should().BeFalse();
        node.WorkerIsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    public async Task WorkerNotRegistered_NoReconciliationRuns()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddClient(),
            storedVersion: 1,
            services: (services, events) => services.AddStepInEveryStage(events));

        await node.StartAsync();

        node.Order.Should().NotContain("step Reconcile");
        node.Order.Should().Contain("step ReadsStoredData");
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    public async Task ReconciliationFails_TheStartFails_AndTheWorkerNeverStarts()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            storedVersion: 1,
            services: (services, events) => services.AddStep(NodeStartupStage.Reconcile, events, new InvalidOperationException("reconcile failed")));

        (await node.StartFailsAsync()).Message.Should().Be("reconcile failed");

        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
        node.Logged("NodeRunning").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    public Task Property_ANodeNeverWritesToTheStoreAndThenFailsAStartupCheck() =>
        RandomCases.ForAllAsync(300, async random =>
        {
            var validOptions = random.Next(4) > 0;
            var failingStage = random.Next(3) switch
            {
                0 => NodeStartupStage.NeedsNoStore,
                1 => NodeStartupStage.ReadsStoredData,
                _ => (NodeStartupStage?)null,
            };
            if (random.Chance())
            {
                failingStage = null;
            }

            var expected = random.Next(1, 5);
            var stored = random.Next(0, expected + 2);
            var autoMigrate = random.Chance();
            var worker = random.Chance();

            using var node = TestNode.Create(
                bellhop =>
                {
                    _ = worker ? bellhop.AddWorker() : bellhop.AddClient();
                    bellhop.Configure(o => o.AutoMigrate = autoMigrate);
                },
                storedVersion: stored,
                expectedVersion: expected,
                configuration: validOptions ? null : new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:00" },
                services: (services, events) =>
                {
                    foreach (var stage in Enum.GetValues<NodeStartupStage>())
                    {
                        services.AddStep(stage, events, stage == failingStage ? new InvalidOperationException("check failed") : null);
                    }
                });

            var accepted = stored <= expected && (stored == expected || autoMigrate || (stored == expected - 1 && stored > 0));
            var shouldRun = validOptions && failingStage is null && accepted;
            var started = await StartAsync(node);

            var context = $"options valid {validOptions}, failing {failingStage}, schema {stored}/{expected}, AutoMigrate {autoMigrate}, worker {worker}";
            started.Should().Be(shouldRun, context);
            node.IsRunning.Should().Be(shouldRun, context);
            node.WorkerIsRunning.Should().Be(shouldRun && worker, context);
            if (!shouldRun)
            {
                node.Order.Should().NotContain(_writes, context);
                (node.Store?.StoredVersion ?? stored).Should().Be(stored, context);
                node.Logged("NodeRunning").Should().BeEmpty(context);
                return;
            }

            var migrated = autoMigrate && stored < expected;
            node.Order.Contains("store MigrateAsync").Should().Be(migrated, context);
            node.Order.Contains("step Reconcile").Should().Be(worker, context);
            node.Store!.StoredVersion.Should().Be(migrated ? expected : stored, context);
            if (autoMigrate)
            {
                node.Store.StoredVersion.Should().Be(expected, "with AutoMigrate on a node runs only on the expected schema");
            }

            node.Order.IndexOf("log NodeRunning").Should().BeGreaterThan(node.Order.LastIndexOf("step Reconcile"), context);
            await node.StopAsync();
        });

    [Theory]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "REQ-19")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SummaryThatCannotBeDescribed_FailsTheStart_BeforeTheNodeConnects(bool worker)
    {
        using var node = TestNode.Create(
            bellhop =>
            {
                _ = worker ? bellhop.AddWorker() : bellhop.AddClient();
                bellhop.AddJob<PlainJob, PlainJobHandler>().AddRecurring<PlainJob>("broken", new UnprintableSchedule());
            },
            storedVersion: 1,
            expectedVersion: 2,
            services: (services, events) => services.AddStepInEveryStage(events));

        (await node.StartFailsAsync()).Message.Should().Be("This schedule cannot be printed.");

        node.Order.Should().Equal("options validated", "log NodeStartFailed");
        node.Store.Should().BeNull("a node that fails a check never migrates or reconciles first");
        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-25")]
    [Trait("Req", "NFR-41")]
    public async Task UnreachableStore_TheHostStartCompletes_BeforeAnyCheckThatReadsStoredData()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, expectedVersion: 2)
            {
                Unreachable = new TimeoutException("The store did not answer."),
                Description = SecretScan.CanaryConnectionString,
            },
            services: (services, events) =>
            {
                services.AddStepInEveryStage(events);
                services.AddSingleton<TimeProvider>(new FakeTimeProvider());
            });

        await node.StartAsync();

        node.Order.Should().Equal("options validated", "step NeedsNoStore", "store created", "store GetSchemaAsync", "log StoreUnreachableAtStartup");
        node.Node.State.Should().Be(NodeState.Starting);
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle().Which.Exception.Should().BeOfType<TimeoutException>();
        node.Logs.Entries.SelectMany(e => SecretScan.Find($"{e.Message} {e.Exception}"))
            .Should().BeEmpty("the store's connection details are never logged");
        node.WorkerIsRunning.Should().BeFalse();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-25")]
    public async Task StoreReachedOnlyAfterTheHostStarted_TheNodeRunsTheRestOfTheStepsInTheFixedOrder_ThenRuns()
    {
        var clock = new WaitRecordingClock(JobNode.Start);
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().AddJob<PlainJob, PlainJobHandler>(),
            store: events => new RecordingJobStore(events, storedVersion: 1, expectedVersion: 2)
            {
                Unreachable = new TimeoutException("The store did not answer."),
            },
            services: (services, events) =>
            {
                services.AddStepInEveryStage(events);
                services.AddSingleton<TimeProvider>(clock);
            });
        await node.StartAsync();

        node.Store!.Unreachable = null;
        await Eventually.Async(() => !clock.Waits.IsEmpty, "the node waits before its next attempt");
        clock.Advance(clock.Waits.First());
        await Eventually.Async(() => node.Logged("NodeRunning").Count == 1, "the node ran");

        node.Order.Should().Equal(
            "options validated",
            "step NeedsNoStore",
            "store created",
            "store GetSchemaAsync",
            "log StoreUnreachableAtStartup",
            "store GetSchemaAsync",
            "log StoreReachedAtStartup",
            "step ReadsStoredData",
            "store MigrateAsync",
            "log SchemaMigrated",
            "store GetSchemaAsync",
            "step Reconcile",
            "log WorkerStarted",
            "log NodeRunning");
        node.IsRunning.Should().BeTrue();
        node.WorkerIsRunning.Should().BeTrue();
        node.Store.StoredVersion.Should().Be(2, "the migration still runs under AutoMigrate once the store answers");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    public async Task SecondStart_IsRefused()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker());
        await node.StartAsync();

        await FluentActions.Awaiting(() => node.Node.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node has already been started*");

        node.Logged("NodeRunning").Should().ContainSingle();
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
        node.Node.State.Should().Be(NodeState.Stopped);
    }

    private sealed class UnprintableSchedule : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) => after.AddHours(1);

        public override string ToString() => throw new InvalidOperationException("This schedule cannot be printed.");
    }

    private static async Task<bool> StartAsync(TestNode node)
    {
        try
        {
            await node.StartAsync();
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or OptionsValidationException)
        {
            SecretScan.Scan(exception);
            return false;
        }
    }
}
