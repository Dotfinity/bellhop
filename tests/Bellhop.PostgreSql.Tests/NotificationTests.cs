using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// LISTEN/NOTIFY on the PostgreSQL store: every write that makes work available for a claim sends NOTIFY on the schema's
/// channel, and no other write does; a store's wait for work ends when another store's write notifies, or at once for
/// news that came while nothing waited; and an idle worker node is woken by a client node's enqueue though its clock
/// never moves, falls back to polling while its listening connection is gone, and is woken again once it reconnects.
/// </summary>
public sealed class NotificationTests(PostgresServer server)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The writes that make work available for a claim.</summary>
    public static TheoryData<string> NotifyingWrites => new(
        "enqueue", "promotion of a scheduled job", "promotion of a failed job", "requeue", "release", "lease recovery to Enqueued",
        "return from Unroutable", "occurrence start", "waiting occurrence start", "queue resumed", "maintenance off",
        "concurrency limit raised", "concurrency limit removed");

    /// <summary>Writes that make no work available for a claim.</summary>
    public static TheoryData<string> QuietWrites => new(
        "schedule for later", "duplicate enqueue", "claim", "success", "failure with a retry", "cancel", "queue paused", "maintenance on",
        "concurrency limit lowered", "lease recovery to DeadLettered", "skipped occurrence", "waiting occurrence", "heartbeat", "recurring add");

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "INV-101")]
    public async Task TheStore_ReportsTransactionalEnqueueAndPushNotifications()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        (await store.GetCapabilitiesAsync(Ct)).Should().Be(
            StoreCapabilities.TransactionalEnqueue | StoreCapabilities.PushNotifications | StoreCapabilities.ResultStorage);
    }

    [Theory]
    [Trait("Req", "TECH-38")]
    [MemberData(nameof(NotifyingWrites))]
    public async Task AWriteThatMakesWorkAvailable_NotifiesTheChannel_AndEndsAnotherStoresWaitForWork(string write)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var writer = await db.CreateMigratedStoreAsync();
        await using var waiter = db.CreateStore();
        await using var channel = await ChannelListener.StartAsync(db);
        var act = await PrepareAsync(db, writer, write);
        await channel.NotificationsSinceLastReadAsync();

        // The waiter's first wait connects it and ends; notifications committed before it listened never reach it.
        await waiter.WaitForWorkAsync(Ct).WaitAsync(Timeout, Ct);
        var wait = waiter.WaitForWorkAsync(Ct);
        await Task.Delay(200, Ct);
        wait.IsCompleted.Should().BeFalse("nothing arrived since the waiter connected");

        await act();

        await wait.WaitAsync(Timeout, Ct);
        (await channel.NotificationsSinceLastReadAsync()).Should().BeGreaterThan(0, $"the {write} makes work available");
    }

    [Theory]
    [Trait("Req", "TECH-38")]
    [MemberData(nameof(QuietWrites))]
    public async Task AWriteThatMakesNoWorkAvailable_SendsNoNotification(string write)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var writer = await db.CreateMigratedStoreAsync();
        await using var channel = await ChannelListener.StartAsync(db);
        var act = await PrepareAsync(db, writer, write);
        await channel.NotificationsSinceLastReadAsync();

        await act();

        (await channel.NotificationsSinceLastReadAsync()).Should().Be(0, $"a {write} makes no job claimable");
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    public async Task ANotificationThatArrivesWhileNothingWaits_EndsTheNextWaitAtOnce_AndOnlyThatOne()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var writer = await db.CreateMigratedStoreAsync();
        await using var waiter = db.CreateStore();
        await waiter.WaitForWorkAsync(Ct).WaitAsync(Timeout, Ct);

        await writer.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);

        await ConsumeKeptNewsAsync(waiter);
        var next = waiter.WaitForWorkAsync(Ct);
        next.IsCompleted.Should().BeFalse("the news was kept once and is gone");
        await writer.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        await next.WaitAsync(Timeout, Ct);
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    public async Task AReconnectAfterTheListeningConnectionWasLost_WakesNoWaiter_AndTheNextNotificationDoes()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await using var writer = await db.CreateMigratedStoreAsync();
        await using var waiter = db.CreateStore(loggerFactory: loggerFactory);
        await waiter.WaitForWorkAsync(Ct).WaitAsync(Timeout, Ct);

        await db.TerminateAsync(await db.ScalarAsync<int>(
            "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN%'"));
        await Polling.UntilAsync(() => Task.FromResult(Logged(logs, "NotificationsLost").Count == 1), "the waiter saw its connection go", Timeout);
        var wait = waiter.WaitForWorkAsync(Ct);
        await Polling.UntilAsync(
            async () => Logged(logs, "NotificationsRestored").Count == 1 && await ListeningSessionsAsync(db) == 1, "the wait reconnected the waiter", Timeout);

        await FluentActions.Awaiting(() => wait.WaitAsync(TimeSpan.FromMilliseconds(500), Ct)).Should().ThrowAsync<TimeoutException>(
            "a reconnect wakes nobody: the nodes polled while the connection was gone");
        await writer.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        await wait.WaitAsync(Timeout, Ct);
    }

    /// <summary>
    /// Calls the wait until one completes at once, as it does once the news that came while nothing waited has reached
    /// the store; a wait that is still pending is cancelled before the next try.
    /// </summary>
    private static async Task ConsumeKeptNewsAsync(PostgreSqlJobStore waiter)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            using var attempt = new CancellationTokenSource();
            var wait = waiter.WaitForWorkAsync(attempt.Token);
            if (wait.IsCompletedSuccessfully)
            {
                return;
            }

            await attempt.CancelAsync();
            try
            {
                await wait;
                return;
            }
            catch (OperationCanceledException)
            {
                // Still pending when cancelled: the news had not reached the store yet.
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "the news reaches the waiter");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-31")]
    public async Task AWait_EndsOnlyByItsToken_WhenNothingArrives_AndADisposedStoreRefusesToWait()
    {
        await using var db = await server.CreateDatabaseAsync();
        var waiter = await db.CreateMigratedStoreAsync();
        await waiter.WaitForWorkAsync(Ct).WaitAsync(Timeout, Ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        using var later = new CancellationTokenSource();

        await FluentActions.Awaiting(() => waiter.WaitForWorkAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        var pending = waiter.WaitForWorkAsync(later.Token);
        await waiter.DisposeAsync();
        await later.CancelAsync();

        await FluentActions.Awaiting(() => pending).Should().ThrowAsync<OperationCanceledException>("a wait in progress still ends by its token");
        await FluentActions.Awaiting(() => waiter.WaitForWorkAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
        await Polling.UntilAsync(async () => await ListeningSessionsAsync(db) == 0, "the disposed store closed its listening connection", Timeout);
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    [Trait("Req", "TECH-37")]
    public async Task AnIdleWorkerNode_IsWokenByAClientNodesEnqueue_PollsWhileItsListeningConnectionIsGone_AndIsWokenAgainOnceItReconnects()
    {
        await using var db = await server.CreateDatabaseAsync();
        var storeLogs = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(storeLogs).SetMinimumLevel(LogLevel.Trace));
        await using var clientStore = await db.CreateMigratedStoreAsync();
        await using var workerStore = db.CreateStore(loggerFactory: loggerFactory);
        await workerStore.MigrateAsync(Ct);
        var now = await db.NowAsync();
        await using var client = await JobNode.StartAsync(clientStore, clock: now);
        await using var worker = await JobNode.StartAsync(workerStore, worker: true, clock: now);
        var start = worker.Clock.GetUtcNow();
        await Polling.UntilAsync(async () => await ListeningSessionsAsync(db) == 1 && worker.Store.ClaimCalls >= 2, "the worker listens and is idle", Timeout);

        var first = (await client.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;

        await Polling.UntilAsync(async () => (await clientStore.GetJobAsync(first, Ct))!.State == JobState.Succeeded, "the notified worker ran the job", Timeout);
        worker.Clock.GetUtcNow().Should().Be(start, "the worker's clock never moved, so no poll explains the claim");
        (await ListeningSessionsAsync(db)).Should().Be(1, "only the worker listens; a node with only the client has no claims to wake");

        await db.TerminateAsync(await db.ScalarAsync<int>(
            "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN%'"));
        await Polling.UntilAsync(() => Task.FromResult(Logged(storeLogs, "NotificationsLost").Count == 1), "the worker saw its listening connection go", Timeout);
        var claimsBefore = worker.Store.ClaimCalls;
        var second = (await client.Client.EnqueueAsync(new PlainJob("b", 2), ct: Ct)).JobId;
        await Task.Delay(1000, Ct);

        (await clientStore.GetJobAsync(second, Ct))!.State.Should().Be(JobState.Enqueued, "without its connection the worker is not woken");
        worker.Store.ClaimCalls.Should().Be(claimsBefore, "and it does not poll before its PollInterval has passed");
        worker.Clock.Advance(worker.PollInterval);
        await Polling.UntilAsync(async () => (await clientStore.GetJobAsync(second, Ct))!.State == JobState.Succeeded, "the worker claimed the job at its poll", Timeout);
        await Polling.UntilAsync(
            async () => Logged(storeLogs, "NotificationsRestored").Count == 1 && await ListeningSessionsAsync(db) == 1,
            "the worker listens again after its next wait",
            Timeout);
        await Task.Delay(200, Ct);

        var restoredAt = worker.Clock.GetUtcNow();
        var third = (await client.Client.EnqueueAsync(new PlainJob("c", 3), ct: Ct)).JobId;

        await Polling.UntilAsync(async () => (await clientStore.GetJobAsync(third, Ct))!.State == JobState.Succeeded, "the notified worker ran the job", Timeout);
        worker.Clock.GetUtcNow().Should().Be(restoredAt, "the notification woke the worker again");
        Logged(storeLogs, "NotificationsLost").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        var restored = Logged(storeLogs, "NotificationsRestored").Should().ContainSingle().Subject;
        (restored.EventId.Id, restored.Level).Should().Be((4002, LogLevel.Information));
        Logged(storeLogs, "NotificationsLost")[0].EventId.Id.Should().Be(4001);
        worker.Logged("WorkWaitFailed").Should().BeEmpty("a lost connection keeps the wait waiting rather than failing it");
    }

    private static List<LogEntry> Logged(CapturingLoggerProvider logs, string name) => [.. logs.Entries.Where(e => e.EventId.Name == name)];

    private static Task<long> ListeningSessionsAsync(TestDatabase db) =>
        db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN%'");

    /// <summary>Brings the store to where <paramref name="write"/> can be made, and returns the write.</summary>
    private static async Task<Func<Task>> PrepareAsync(TestDatabase db, PostgreSqlJobStore store, string write)
    {
        var occurrences = new PostgresOccurrences(db, store);
        JobId id;
        ClaimedJob? claimed;
        switch (write)
        {
            case "enqueue":
                return () => store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
            case "schedule for later":
                return () => store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromHours(1)), "client", Ct);
            case "duplicate enqueue":
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "k"), "client", Ct);
                return () => store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "k"), "client", Ct);
            case "promotion of a scheduled job":
                id = await PostgresJobs.InStateAsync(db, store, JobState.Scheduled);
                await db.MoveBackAsync(id, "scheduled_at", 2 * 24 * 3600);
                return async () => (await store.PromoteDueJobsAsync(10, "node-a", Ct)).Should().Equal(id);
            case "promotion of a failed job":
                id = await PostgresJobs.InStateAsync(db, store, JobState.Failed);
                await db.MoveBackAsync(id, "retry_at", 2 * 3600);
                return async () => (await store.PromoteDueJobsAsync(10, "node-a", Ct)).Should().Equal(id);
            case "requeue":
                id = await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered);
                return async () => (await store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
            case "release":
                id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
                claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], Lease), Ct))!;
                return async () => (await store.ReleaseJobAsync(id, claimed.LeaseToken, "node-a", Ct)).Should().BeTrue();
            case "lease recovery to Enqueued" or "lease recovery to DeadLettered":
                id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: write.EndsWith("Enqueued", StringComparison.Ordinal) ? 3 : 1), "client", Ct)).JobId;
                await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], Lease), Ct);
                await db.MoveBackAsync(id, "lease_expires_at", 120);
                return async () => (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle(j => j.Id == id);
            case "return from Unroutable":
                id = await PostgresJobs.InStateAsync(db, store, JobState.Unroutable);
                return async () =>
                {
                    var heartbeat = new NodeHeartbeat("node-b", ["PlainJob"]);
                    await store.RecordHeartbeatAsync(heartbeat, Ct);
                    (await store.ReturnUnroutableJobsAsync(heartbeat, 10, Ct)).Should().Equal(id);
                };
            case "heartbeat":
                return () => store.RecordHeartbeatAsync(new NodeHeartbeat("node-b", ["PlainJob"]), Ct);
            case "occurrence start":
                return async () => (await occurrences.CreateAsync("sync", OverlapPolicy.Skip)).Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
            case "skipped occurrence":
                await occurrences.StartedAsync("sync", OverlapPolicy.Skip, JobState.Processing);
                return async () => (await occurrences.CreateAsync("sync", OverlapPolicy.Skip)).Occurrence.State.Should().Be(RecurringOccurrenceState.Skipped);
            case "waiting occurrence":
                await occurrences.StartedAsync("sync", OverlapPolicy.Queue, JobState.Processing);
                return async () => (await occurrences.CreateAsync("sync", OverlapPolicy.Queue)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
            case "waiting occurrence start":
                var earlier = await occurrences.StartedAsync("sync", OverlapPolicy.Queue, JobState.Processing);
                await occurrences.CreateAsync("sync", OverlapPolicy.Queue);
                await occurrences.MoveAsync(earlier, JobState.Succeeded);
                return async () => (await occurrences.StartWaitingAsync()).Should().ContainSingle();
            case "recurring add":
                return () => store.AddRecurringJobAsync(PostgresOccurrences.Recurring("sync"), Ct);
            case "claim":
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
                return () => store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], Lease), Ct);
            case "success" or "failure with a retry":
                id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
                claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], Lease), Ct))!;
                return write == "success"
                    ? () => store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node-a", null, Ct)
                    : () => store.MarkJobFailedAsync(id, claimed.LeaseToken, "node-a", Failure, TimeSpan.FromMinutes(5), JobTransitionReason.Failed, null, Ct);
            case "cancel":
                id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
                return () => store.CancelJobAsync(id, "operator", Ct);
            case "queue paused":
                return () => store.SetQueuePausedAsync("default", true, Ct);
            case "queue resumed":
                await store.SetQueuePausedAsync("default", true, Ct);
                return () => store.SetQueuePausedAsync("default", false, Ct);
            case "maintenance on":
                return () => store.SetMaintenanceAsync(true, Ct);
            case "maintenance off":
                await store.SetMaintenanceAsync(true, Ct);
                return () => store.SetMaintenanceAsync(false, Ct);
            case "concurrency limit raised":
                await store.SetQueueConcurrencyLimitAsync("default", 1, Ct);
                return () => store.SetQueueConcurrencyLimitAsync("default", 2, Ct);
            case "concurrency limit removed":
                await store.SetQueueConcurrencyLimitAsync("default", 1, Ct);
                return () => store.SetQueueConcurrencyLimitAsync("default", null, Ct);
            case "concurrency limit lowered":
                await store.SetQueueConcurrencyLimitAsync("default", 3, Ct);
                return () => store.SetQueueConcurrencyLimitAsync("default", 1, Ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, "Not a write the tests make.");
        }
    }
}
