using System.Data.Common;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

public sealed class SchemaStartupTests
{
    [Fact]
    [Trait("Req", "REQ-21")]
    public void AutoMigrate_IsOnByDefault() => new BellhopOptions().AutoMigrate.Should().BeTrue();

    [Theory]
    [Trait("Req", "REQ-21")]
    [Trait("Req", "REQ-22")]
    [InlineData("Development")]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task AutoMigrateNotSet_MigratesAnOlderStore_InEveryEnvironment(string environment)
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker(), storedVersion: 1, expectedVersion: 2, environment: environment);

        await node.StartAsync();

        node.Host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName.Should().Be(environment);
        node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.AutoMigrate.Should().BeTrue();
        node.Store!.StoredVersion.Should().Be(2);
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Theory]
    [Trait("Req", "REQ-21")]
    [Trait("Req", "REQ-23")]
    [InlineData("code", 2)]
    [InlineData("configuration", 2)]
    [InlineData("code", 1)]
    [InlineData("configuration", 1)]
    public async Task AutoMigrateSetToFalse_AppliesNoMigration_AndTheSchemaRuleDecides(string where, int storedVersion)
    {
        using var node = TestNode.Create(
            bellhop =>
            {
                bellhop.AddWorker();
                if (where == "code")
                {
                    bellhop.Configure(o => o.AutoMigrate = false);
                }
            },
            storedVersion: storedVersion,
            expectedVersion: 3,
            configuration: where == "configuration" ? new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = "false" } : null);

        if (storedVersion == 2)
        {
            await node.StartAsync();
            node.IsRunning.Should().BeTrue("one version older is accepted");
            await node.StopAsync();
        }
        else
        {
            (await node.StartFailsAsync()).Message.Should().Contain("Bellhop:AutoMigrate is false");
            node.IsRunning.Should().BeFalse("two versions older is not");
        }

        node.Order.Should().NotContain("store MigrateAsync");
    }

    [Theory]
    [Trait("Req", "REQ-22")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AutoMigrateOn_OlderStore_AppliesTheMigrationsUpToTheExpectedVersion_AndLogsThem(int storedVersion)
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker(), storedVersion: storedVersion, expectedVersion: 3);

        await node.StartAsync();

        node.Store!.Applied.Select(m => m.Version).Should().Equal(Enumerable.Range(storedVersion + 1, 3 - storedVersion));
        node.Store.StoredVersion.Should().Be(3);
        var log = node.Logged("SchemaMigrated").Should().ContainSingle().Subject;
        log.EventId.Id.Should().Be(1008);
        log.Message.Should().StartWith($"Bellhop migrated the store's schema from version {storedVersion} to version 3: applied ");
        foreach (var migration in node.Store.Applied)
        {
            log.Message.Should().Contain($"{migration.Version} ({migration.Description})");
        }

        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    public async Task ExpectedSchema_NothingIsAppliedOrLogged()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker(), storedVersion: 2, expectedVersion: 2);

        await node.StartAsync();

        node.Order.Should().NotContain("store MigrateAsync");
        node.Logged("SchemaMigrated").Should().BeEmpty();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    public async Task InMemoryStore_HasTheExpectedSchema_AndNeedsNoMigration()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker());

        await node.StartAsync();

        node.Logged("SchemaMigrated").Should().BeEmpty();
        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("Store: InMemoryJobStore, namespace default, schema version 1 (expected 1)");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    public async Task MigrationFailsPartWay_FailsTheStart_WithTheVersionsAndTheCause_AndKeepsWhatWasApplied()
    {
        var cause = new IOException("permission denied for schema bellhop");
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 4) { MigrationFailure = cause, MigrationFailsAfter = 2 },
            services: (services, events) => services.AddStep(NodeStartupStage.Reconcile, events));

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().StartWith("Bellhop could not migrate the store's schema from version 1 to version 4.");
        failure.InnerException.Should().BeSameAs(cause);
        node.Store!.StoredVersion.Should().Be(2, "the migration applied before the failure stays applied");
        node.Logged("NodeStartFailed").Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
        node.Order.Should().NotContain("step Reconcile");
        node.IsRunning.Should().BeFalse();
        node.WorkerIsRunning.Should().BeFalse();
        node.Logged("NodeRunning").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    public async Task MigrationThatStopsShortOfTheExpectedVersion_FailsTheStart()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 3) { MigrationStopsAt = 2 });

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Be(
            "Bellhop migrated the store's schema, but the store reports version 2 afterwards, not the expected version 3. " +
            "The node does not run on a schema it did not finish migrating.");
        node.Logged("SchemaMigrated").Should().ContainSingle("what was applied is still logged");
        node.IsRunning.Should().BeFalse();
        node.WorkerIsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-25")]
    public async Task ReadingTheSchemaFailsAfterMigrating_WhatWasAppliedIsStillLogged_AndTheStoreIsRetried()
    {
        var blip = new TimeoutException("network blip");
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 3) { ReadFailureAfterMigration = blip });

        await node.StartAsync();

        node.Logged("SchemaMigrated").Should().ContainSingle().Which.Message.Should().Be(
            "Bellhop migrated the store's schema from version 1 to version 3: applied 2 (step 2), 3 (step 3).");
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle().Which.Exception.Should().BeSameAs(blip,
            "a store that stops answering after migrating is an outage, not a failed start");
        node.Logged("NodeStartFailed").Should().BeEmpty();
        node.Node.State.Should().Be(NodeState.Starting);
        node.IsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    public async Task MigrationThatAppliesNothing_LogsTheVersionTheNodeFound_NotAMigration()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 0, 3) { MigratedMeanwhileTo = 3 });

        await node.StartAsync();

        node.Logged("SchemaMigrated").Select(l => l.Message).Should().BeEmpty("this node applied no migration");
        var found = node.Logged("SchemaFoundMigrated").Should().ContainSingle().Subject;
        (found.EventId.Id, found.Level).Should().Be((1029, LogLevel.Information));
        found.Message.Should().Be(
            "Bellhop found the store's schema already migrated to version 3, by another node or a migration script, since " +
            "this node read version 0; this node applied nothing.");
        node.Order.Should().ContainInOrder("store MigrateAsync", "store GetSchemaAsync", "log SchemaFoundMigrated", "log NodeRunning");
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Theory]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    [InlineData(2, "Bellhop's migration applied nothing, but the store reports version 2 afterwards, not the expected version 3.")]
    [InlineData(4, "The store's schema is version 4, newer than version 3")]
    public async Task MigrationThatAppliesNothing_AndFindsAnotherVersionThanExpected_FailsTheStart_WithoutLoggingItFound(
        int found,
        string reason)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 3) { MigratedMeanwhileTo = found });

        var failure = await node.StartFailsAsync();

        failure.Message.Should().StartWith(reason);
        node.Logged("SchemaMigrated").Should().BeEmpty();
        node.Logged("SchemaFoundMigrated").Should().BeEmpty("the node does not run on the version it found");
        node.IsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-25")]
    public async Task MigrationThatAppliesNothing_ThenReadingTheSchemaFails_LogsNeitherAMigrationNorAFind_AndTheStoreIsRetried()
    {
        var blip = new TimeoutException("network blip");
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 3) { MigratedMeanwhileTo = 3, ReadFailureAfterMigration = blip });

        await node.StartAsync();

        node.Logged("SchemaMigrated").Should().BeEmpty();
        node.Logged("SchemaFoundMigrated").Should().BeEmpty("the node has not read the version it would run on");
        node.Logged("StoreUnreachableAtStartup").Should().ContainSingle().Which.Exception.Should().BeSameAs(blip);
        node.Node.State.Should().Be(NodeState.Starting);
    }

    [Fact]
    [Trait("Req", "REQ-22")]
    public async Task MigrationCancelledByTheHost_IsNotWrappedOrLoggedAsAFailure()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 2) { MigrationFailure = new OperationCanceledException(cancellation.Token) });

        await FluentActions.Awaiting(() => node.Node.StartAsync(cancellation.Token)).Should().ThrowExactlyAsync<OperationCanceledException>();

        node.Logged("NodeStartFailed").Should().BeEmpty();
        node.Node.State.Should().Be(NodeState.StartupFailed);
    }

    [Theory]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "SCN-3")]
    [InlineData(1, 3)]
    [InlineData(0, 2)]
    [InlineData(0, 1)]
    public async Task AutoMigrateOff_SchemaTooOld_FailsTheStart_WithTheScriptsPath(int storedVersion, int expectedVersion)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().Configure(o => o.AutoMigrate = false),
            storedVersion: storedVersion,
            expectedVersion: expectedVersion);

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Contain(RecordingJobStore.Script)
            .And.Contain($"needs version {expectedVersion}")
            .And.Contain("Bellhop:AutoMigrate is false")
            .And.Contain("set Bellhop:AutoMigrate to true");
        failure.Message.Should().StartWith(storedVersion == 0 ? "The store has no Bellhop schema" : $"The store's schema is version {storedVersion}");
        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
        node.Order.Should().NotContain("store MigrateAsync");
        node.Store!.StoredVersion.Should().Be(storedVersion);
    }

    [Fact]
    [Trait("Req", "REQ-23")]
    public void AutoMigrateOff_SchemaTooOld_MessageForTwoVersionsBehind()
    {
        var check = () => BellhopHostedService.IsMigrationDue(new StoreSchema(1, 3, "BellhopSchema.GetScript(\"postgres\", fromVersion: 1)"), autoMigrate: false);

        check.Should().Throw<InvalidOperationException>().WithMessage(
            "The store's schema is version 1, but this version of Bellhop needs version 3 or 2, and Bellhop:AutoMigrate is " +
            "false. Apply the migration script from BellhopSchema.GetScript(\"postgres\", fromVersion: 1), then restart; or set " +
            "Bellhop:AutoMigrate to true to migrate at startup.");
    }

    [Fact]
    [Trait("Req", "REQ-23")]
    public void AutoMigrateOff_StoreWithoutAScript_StillSaysWhatToApply() =>
        FluentActions.Invoking(() => BellhopHostedService.IsMigrationDue(new StoreSchema(0, 1), autoMigrate: false))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("The store has no Bellhop schema, but this version of Bellhop needs version 1, and Bellhop:AutoMigrate is false. Apply the store's migration script, then restart*");

    // A store whose statements need its newest columns declares that version as its minimum, so a node with AutoMigrate
    // off refuses the version before instead of starting and failing every statement.
    [Theory]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "REQ-43")]
    [InlineData(4, 5, 5, true, "5")]
    [InlineData(5, 5, 5, false, "5")]
    [InlineData(3, 5, 3, false, "3 to 5")]
    [InlineData(2, 5, 3, true, "3 to 5")]
    [InlineData(4, 5, null, false, "5 or 4")]
    [InlineData(3, 5, null, true, "5 or 4")]
    public void AutoMigrateOff_TheStoresMinimumVersion_DecidesTheOldestSchemaTheNodeRunsOn(
        int storedVersion, int expectedVersion, int? minimumVersion, bool refused, string accepted)
    {
        var schema = new StoreSchema(storedVersion, expectedVersion, minimumVersion: minimumVersion);
        var check = () => BellhopHostedService.IsMigrationDue(schema, autoMigrate: false);

        if (refused)
        {
            check.Should().Throw<InvalidOperationException>()
                .WithMessage($"The store's schema is version {storedVersion}, but this version of Bellhop needs version {accepted}, *");
        }
        else
        {
            check.Should().NotThrow().Which.Should().BeFalse("the node runs on the schema as it is");
        }
    }

    [Theory]
    [Trait("Req", "REQ-23")]
    [InlineData(5, 0)]
    [InlineData(5, 6)]
    [InlineData(1, 2)]
    public void StoreSchema_RefusesAMinimumVersionOutsideOneToTheExpectedVersion(int expectedVersion, int minimumVersion) =>
        FluentActions.Invoking(() => new StoreSchema(1, expectedVersion, minimumVersion: minimumVersion))
            .Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("minimumVersion");

    [Theory]
    [Trait("Req", "REQ-23")]
    [InlineData(5, 4)]
    [InlineData(1, 1)]
    public void StoreSchema_WithoutAMinimumVersion_TakesTheVersionBeforeTheExpectedOne(int expectedVersion, int minimumVersion) =>
        new StoreSchema(0, expectedVersion).MinimumVersion.Should().Be(minimumVersion);

    [Theory]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "REQ-43")]
    [InlineData(3, 3, false, false)]
    [InlineData(2, 3, false, false)]
    [InlineData(3, 3, true, false)]
    [InlineData(2, 3, true, true)]
    [InlineData(1, 3, true, true)]
    [InlineData(0, 3, true, true)]
    [InlineData(0, 1, true, true)]
    public void AcceptedSchemas_DoNotFailTheStart(int storedVersion, int expectedVersion, bool autoMigrate, bool migrationDue) =>
        BellhopHostedService.IsMigrationDue(new StoreSchema(storedVersion, expectedVersion), autoMigrate).Should().Be(migrationDue);

    [Fact]
    [Trait("Req", "REQ-23")]
    public async Task AutoMigrateOff_OneVersionOlder_RunsOnIt_WithoutMigrating()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().Configure(o => o.AutoMigrate = false),
            storedVersion: 2,
            expectedVersion: 3);

        await node.StartAsync();

        node.IsRunning.Should().BeTrue();
        node.WorkerIsRunning.Should().BeTrue();
        node.Order.Should().NotContain("store MigrateAsync");
        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("schema version 2 (expected 3)");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-43")]
    [Trait("Req", "REQ-22")]
    public async Task NewerNodeMigratesPastTheExpectedVersion_WhileThisNodeStarts_FailsTheStart_AsANewerSchema()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            store: events => new RecordingJobStore(events, 1, 2) { MigratedMeanwhileTo = 3 },
            services: (services, events) => services.AddStep(NodeStartupStage.Reconcile, events));

        var failure = await node.StartFailsAsync();

        failure.Message.Should().StartWith(
            "The store's schema is version 3, newer than version 2, which this version of Bellhop expects: the library is older than the schema.");
        node.Order.Should().NotContain("step Reconcile");
        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-43")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewerSchema_FailsTheStart_NamingBothVersions_AndNothingIsMigrated(bool autoMigrate)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().Configure(o => o.AutoMigrate = autoMigrate),
            storedVersion: 4,
            expectedVersion: 3);

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().StartWith(
            "The store's schema is version 4, newer than version 3, which this version of Bellhop expects: the library is older than the schema.");
        node.Order.Should().NotContain("store MigrateAsync");
        node.Store!.StoredVersion.Should().Be(4);
        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
        node.Logged("NodeStartFailed").Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "REQ-43")]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    public void StoreSchema_RejectsVersionsOutOfRange(int storedVersion, int expectedVersion) =>
        FluentActions.Invoking(() => new StoreSchema(storedVersion, expectedVersion)).Should().Throw<ArgumentOutOfRangeException>();

    [Fact]
    [Trait("Req", "REQ-22")]
    public async Task StoreThatReportsNoSchema_FailsTheStart_NamingTheStore()
    {
        using var node = TestNode.Create(bellhop => bellhop.UseStore(new NullSchemaStore()).AddWorker());

        (await node.StartFailsAsync()).Message.Should().Be(
            $"The store {typeof(NullSchemaStore).FullName} returned no schema from GetSchemaAsync; it must report its schema versions.");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task InMemoryStore_ReportsTheExpectedSchema_AndAppliesNothing()
    {
        IJobStore store = new InMemoryJobStore(new Microsoft.Extensions.Time.Testing.FakeTimeProvider());

        var schema = await store.GetSchemaAsync(TestContext.Current.CancellationToken);
        (schema.StoredVersion, schema.ExpectedVersion).Should().Be((1, 1));
        (await store.MigrateAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.GetSchemaAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.MigrateAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class NullSchemaStore : IJobStore
    {
        public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => Task.FromResult(DateTimeOffset.UnixEpoch);

        public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => Task.FromResult<StoreSchema>(null!);

        public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SchemaMigration>>([]);

        public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(StoreCapabilities.None);

        public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) => throw new NotSupportedException("This store keeps no jobs.");

        public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct) =>
            throw new NotSupportedException("This store keeps no jobs.");

        public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
            throw new NotSupportedException("This store keeps no jobs.");

        public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
            throw new NotSupportedException("This store keeps no jobs.");

        public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
            throw new NotSupportedException("This store keeps no jobs.");

        public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) => Task.FromResult<BatchInfo?>(null);

        public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
            TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BatchRemoval>>([]);

        public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) => Task.FromResult<JobInfo?>(null);

        public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) => Task.FromResult(new JobPromotion([], null));

        public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) => Task.FromResult<ClaimedJob?>(null);

        public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
            Task.FromResult<DateTimeOffset?>(null);

        public Task<ResolvedContinuations?> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            Task.FromResult<ResolvedContinuations?>(null);

        public Task<ResolvedContinuations?> MarkJobFailedAsync(
            JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            Task.FromResult<ResolvedContinuations?>(null);

        public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobTransition>?>(null);

        public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) => Task.FromResult(false);

        public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) =>
            Task.FromResult(new ProcessingControls { MaintenanceOn = false, Queues = [] });

        public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobId>>([]);

        public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
            TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobInfo>>([]);

        public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
            Task.FromResult(LeaseRecovery.None);

        public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
            Task.FromResult<JobCancellation?>(null);

        public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobId>>([]);

        public Task<ResolvedContinuations?> MarkJobCancelledAsync(
            JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            Task.FromResult<ResolvedContinuations?>(null);

        public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) => Task.FromResult(false);

        public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
            Task.FromResult(JobLogAppendOutcome.NotHeld);

        public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) => Task.FromResult<JobLog?>(null);

        public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
            Task.FromResult<JobRequeue?>(null);

        public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobId>>([]);

        public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
            Task.FromResult<JobDeletion?>(null);

        public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeRecord>>([]);

        public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => Task.FromResult(TimeSpan.Zero);

        public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);

        public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) => Task.FromResult(false);

        public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OccurrenceDecision>>([]);

        public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RecurringOccurrence>>([]);

        public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RecurringOccurrenceRun>>([]);

        public Task<JobRemoval> RemoveExpiredJobsAsync(
            TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
            Task.FromResult(JobRemoval.None);

        public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
            Task.FromResult<RecurringJobOutcome?>(null);

        public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);

        public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
            Task.FromResult<RecurringJobWriteResult?>(null);

        public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RecurringMiss>>([]);

        public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) => Task.FromResult(0);

        public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
            Task.FromResult(new JobClaimById(JobClaimByIdOutcome.NotEnqueued));

        public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());

        public Task WaitForWorkAsync(CancellationToken ct) => new TaskCompletionSource().Task.WaitAsync(ct);

        public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) => throw new NotSupportedException("This store keeps no jobs.");

        public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobSummary>>([]);

        public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
            Task.FromResult<NotificationLease?>(null);

        public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
            Task.FromResult<DateTimeOffset?>(null);

        public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) => Task.FromResult(false);

        public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => Task.FromResult<NotificationLease?>(null);

        public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => Task.FromResult<NotificationRuleSet?>(null);

        public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
            Task.FromResult<NotificationDelivery?>(null);

        public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
            Task.FromResult<NotificationDelivery?>(null);

        public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NotificationDelivery>>([]);

        public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NotificationDelivery>>([]);

        public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
            Task.FromResult<NotificationDelivery?>(null);

        public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NotificationDelivery>>([]);

        public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
            Task.FromResult<NotificationDelivery?>(null);

        public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NotificationDelivery>?>(null);

        public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
            Task.FromResult<NotificationEvaluationResult?>(null);

        public Task RecordNodeStoppedAsync(string node, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) => Task.FromResult(false);

        public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) => Task.FromResult<ApiKeyInfo?>(null);

        public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiKeyInfo>>([]);

        public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) => Task.FromResult(ApiKeyRevocationOutcome.NotFound);

        public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);

        public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeSample>>([]);

        public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) => Task.FromResult(0);

        public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) => Task.FromResult(0L);

        public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<LaunchInfo>>([]);

        public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) => Task.FromResult(new TagSummaryList { Tags = [] });

        public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<ThrottleKeyState>>([]);

        public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeRecord>>([]);

        public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeSample>>([]);

        public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);

        public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, RecurringJobOutcome>>(new Dictionary<string, RecurringJobOutcome>());

        public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiKeyInfo>>([]);
        public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) => Task.FromResult<ApiKeyInfo?>(null);
        public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<SeenNode>>([]);
        public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct) => Task.FromResult<DateTimeOffset?>(null);
        public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct) => Task.FromResult<RecurringJobRecord?>(null);





        public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<QueueSummary>>([]);

        public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) => Task.FromResult(false);

        public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ThrottleSettings>>([]);

        public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) => throw new NotSupportedException("This store keeps no jobs.");

        public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
            Task.FromResult<ResolvedContinuations?>(null);

        public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) => Task.FromResult<StoredResult?>(null);

        public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => Task.FromResult(false);

        public Task<long> CountAsync(string index, string value, CancellationToken ct) => Task.FromResult(0L);

        public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobId>>([]);
    }
}
