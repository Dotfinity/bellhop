using System.Collections.Concurrent;
using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

public sealed class StoreSelectionTests
{
    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task NoStoreConfigured_NodeUsesTheInMemoryStore()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker());

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Node().Store.Should().BeOfType<InMemoryJobStore>();
        host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(host.Node().Store);
        host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(host.Node().Store);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task InMemoryStore_KeepsTheApplicationsClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 10, 8, 0, 0, TimeSpan.Zero));
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop();
        builder.Services.AddSingleton<TimeProvider>(clock);
        using var host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        (await host.Node().Store!.GetUtcNowAsync(TestContext.Current.CancellationToken)).Should().Be(clock.GetUtcNow());
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [Trait("Req", "REQ-15")]
    [InlineData("factory")]
    [InlineData("instance")]
    public async Task StoreConfigured_NodeUsesThatStore_AndNotTheInMemoryOne(string form)
    {
        var events = new ConcurrentQueue<string>();
        var shared = new RecordingJobStore(events);
        using var host = HostingTesting.Build(bellhop =>
        {
            _ = form == "factory" ? bellhop.UseStore(_ => shared) : bellhop.UseStore(shared);
            bellhop.AddWorker();
        });

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Node().Store.Should().BeSameAs(shared);
        host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(shared);
        host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(shared);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task UseInMemoryStore_IsTheSameAsConfiguringNone()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.UseInMemoryStore());

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Node().Store.Should().BeOfType<InMemoryJobStore>();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task TwoNodesGivenOneInMemoryStore_ShareIt()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider());
        using var first = HostingTesting.Build(bellhop => bellhop.UseStore(store).AddWorker());
        using var second = HostingTesting.Build(bellhop => bellhop.UseStore(store).AddClient());

        await first.StartAsync(TestContext.Current.CancellationToken);
        await second.StartAsync(TestContext.Current.CancellationToken);

        first.Node().Store.Should().BeSameAs(store);
        second.Node().Store.Should().BeSameAs(store);
        await first.StopAsync(TestContext.Current.CancellationToken);
        await second.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task StoreInstance_IsNotDisposedByTheHostsThatShareIt()
    {
        var store = new DisposableJobStore();
        var first = HostingTesting.Build(bellhop => bellhop.UseStore(store).AddWorker());
        using var second = HostingTesting.Build(bellhop => bellhop.UseStore(store).AddClient());
        await first.StartAsync(TestContext.Current.CancellationToken);
        await second.StartAsync(TestContext.Current.CancellationToken);
        first.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(store);
        second.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(store);

        await first.StopAsync(TestContext.Current.CancellationToken);
        first.Dispose();

        store.Disposals.Should().Be(0, "the application owns a store it gave to UseStore");
        second.Services.GetRequiredService<IJobStore>().Should().BeSameAs(store);
        await second.StopAsync(TestContext.Current.CancellationToken);
        second.Dispose();
        store.Disposals.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-15")]
    [Trait("Req", "INV-125")]
    [InlineData("none", null)]
    [InlineData("none", "orders")]
    [InlineData("in-memory", null)]
    [InlineData("in-memory", "orders")]
    [InlineData("instance", null)]
    [InlineData("instance", "orders")]
    public async Task InMemoryStore_IsResolvedAsTheNodesNamespacesStore_BeforeAndAfterTheStart(string form, string? configured)
    {
        var instance = new InMemoryJobStore(new FakeTimeProvider());
        var expectedNamespace = configured ?? StoreNamespace.Default;
        using var host = HostingTesting.Build(
            bellhop =>
            {
                _ = form switch
                {
                    "in-memory" => bellhop.UseInMemoryStore(),
                    "instance" => bellhop.UseStore(instance),
                    _ => bellhop,
                };
                bellhop.AddWorker();
            },
            configured is null ? null : new Dictionary<string, string?> { ["Bellhop:Namespace"] = configured });

        var before = host.Services.GetRequiredService<IJobStore>();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var store = before.Should().BeOfType<InMemoryJobStore>().Subject;
        store.ForNamespace(expectedNamespace).Should().BeSameAs(store, "the store is bound to the node's namespace, {0}", expectedNamespace);
        if (form == "instance")
        {
            store.Should().BeSameAs(instance.ForNamespace(expectedNamespace), "the given store is used in the node's namespace");
        }

        host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(store);
        host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(store, "the store resolved before the start is the one after it");
        host.Node().Store.Should().BeSameAs(store);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    [Trait("Req", "INV-125")]
    public async Task StoreInstanceOfAnotherType_IsUsedAsGivenUnderANamespace_AndNeverDisposedByTheHost()
    {
        var store = new DisposableJobStore(StoreCapabilities.Namespaces);
        var host = HostingTesting.Build(bellhop => bellhop.UseStore(store).AddWorker(), new Dictionary<string, string?> { ["Bellhop:Namespace"] = "orders" });
        host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(store, "the application created the store for its namespace");

        await host.StartAsync(TestContext.Current.CancellationToken);
        host.Node().Store.Should().BeSameAs(store);
        host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(store);
        await host.StopAsync(TestContext.Current.CancellationToken);
        host.Dispose();

        store.Disposals.Should().Be(0, "the application owns a store it gave to UseStore, whatever the namespace");
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task StoreFromAFactory_IsDisposedOnce_WithTheHost()
    {
        DisposableJobStore? created = null;
        var host = HostingTesting.Build(bellhop => bellhop.UseStore(_ => created = new DisposableJobStore()).AddWorker());
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
        created!.Disposals.Should().Be(0, "stopping is not disposing");

        host.Dispose();

        created.Disposals.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public void SecondStore_FailsRegistration_NamingBoth()
    {
        var services = new ServiceCollection();

        FluentActions.Invoking(() => services.AddBellhop(bellhop => bellhop.UseInMemoryStore().UseStore(_ => new InMemoryJobStore(new FakeTimeProvider()))))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("Bellhop already uses the in-memory store; it cannot also use a store from a factory. Configure one store.");
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public void SecondStoreInAnotherAddBellhopCall_FailsToo()
    {
        var services = new ServiceCollection().AddBellhop(bellhop => bellhop.UseInMemoryStore());

        FluentActions.Invoking(() => services.AddBellhop(bellhop => bellhop.UseInMemoryStore()))
            .Should().Throw<InvalidOperationException>().WithMessage("*already uses the in-memory store*");
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task StoreThatCannotBeCreated_FailsTheStart_AndIsLogged()
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseStore(_ => null!).AddWorker());
        using var host = builder.Build();

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The store factory given to UseStore returned null; it must return the store.");

        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 1002 && e.EventId.Name == "NodeStartFailed")
            .Which.Exception.Should().BeOfType<InvalidOperationException>();
        host.WorkerIsRunning().Should().BeFalse("the worker starts only after the store");
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task StoreThatTimesOut_FailsTheStart_AndIsLogged()
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseStore(_ => throw new TaskCanceledException("connect timed out")));
        using var host = builder.Build();

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<TaskCanceledException>().WithMessage("connect timed out");

        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 1002)
            .Which.Exception.Should().BeOfType<TaskCanceledException>();
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public async Task StartCancelledByTheHost_IsNotLoggedAsAFailure()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseStore(_ => throw new OperationCanceledException(cancellation.Token)));
        using var host = builder.Build();

        await FluentActions.Awaiting(() => host.Node().StartAsync(cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        logs.Entries.Should().NotContain(e => e.EventId.Id == 1002);
    }

    [Fact]
    [Trait("Req", "REQ-15")]
    public void NullStore_IsRejected()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop.UseStore((IJobStore)null!)))
            .Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop.UseStore((Func<IServiceProvider, IJobStore>)null!)))
            .Should().Throw<ArgumentNullException>();
    }
}

/// <summary>A store that counts how often it is disposed.</summary>
internal sealed class DisposableJobStore(StoreCapabilities capabilities = StoreCapabilities.None) : IJobStore, IDisposable
{
    public int Disposals { get; private set; }

    public void Dispose() => Disposals++;

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => Task.FromResult(DateTimeOffset.UnixEpoch);

    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => Task.FromResult(new StoreSchema(1, 1));

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SchemaMigration>>([]);

    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(capabilities);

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
