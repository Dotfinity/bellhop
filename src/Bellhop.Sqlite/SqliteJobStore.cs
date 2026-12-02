using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Sqlite;

/// <summary>
/// The job store on a SQLite database file, through plain ADO.NET (Microsoft.Data.Sqlite), for a single node. Every
/// Bellhop table carries the configured prefix; <see cref="MigrateAsync"/> creates and upgrades them with the
/// migrations embedded in this assembly.
/// </summary>
/// <remarks>
/// <para>
/// One node owns the file. Two nodes, or two processes, on one file are unsupported and undefined, and the store does
/// not check for them. Inside the node, any number of workers share the store.
/// </para>
/// <para>
/// A store works in the namespace it was created for (<see cref="BellhopOptions.Namespace"/>), which every statement
/// takes as a parameter, as the PostgreSQL store's do. <see cref="ForNamespace"/> gives a store of another namespace
/// over the same file, write gate and connection pool.
/// </para>
/// <para>
/// Every write runs in a write transaction (<c>BEGIN IMMEDIATE</c>), under a gate that all the stores of one owner
/// share. SQLite has one writer at a time, so what a write reads before it writes cannot change in between: a
/// check-then-act inside one write is atomic, with no row locks. The gate only makes the node's writers queue in
/// memory instead of polling SQLite's lock. Write-ahead logging lets reads run beside the writer.
/// </para>
/// <para>
/// The store's clock is the <see cref="TimeProvider"/> it is given, read once per call (inside the gate for a write)
/// and passed to SQL as a parameter. SQLite runs inside the node's process, so the database's clock and the node's are
/// one machine's. Times are kept as UTC ticks, so a time keeps every tick.
/// </para>
/// <para>
/// Job ids are the rows' AUTOINCREMENT ids written as 19 digits, so their ordinal order is creation order and no id is
/// reused; an id in any other form names no job here. Lease tokens come from a counter and are never issued twice.
/// </para>
/// <para>
/// No notifications are pushed: <see cref="WaitForWorkAsync"/> ends only when cancelled, and an idle node polls every
/// PollInterval.
/// </para>
/// </remarks>
internal sealed class SqliteJobStore : IJobStore, IAsyncDisposable, IDisposable
{
    private const int IdLength = 19;

    // SQLite's result code for a database whose lock another connection holds.
    private const int SqliteBusy = 5;

    // How long one attempt at the migration's write lock waits, in seconds, the least Microsoft.Data.Sqlite's busy
    // handling takes. It waits synchronously, so the attempts are kept short and ct is checked between them.
    private const int MigrationLockAttemptSeconds = 1;

    private const string NotYetImplemented = "Implemented in a later phase of the SQLite store.";

    // Pooled, with foreign keys on, which the schema's ON DELETE CASCADE needs.
    private readonly string _connectionString;

    // The same, never pooled: a migration's connection is closed when it ends, which rolls back what it left open.
    private readonly string _migrationConnectionString;

    private readonly string _tablePrefix;
    private readonly SqliteStoreSql _sql;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly string _namespace;

    // Serialises the writes of the owner and of every store ForNamespace gave, as they share one database file.
    private readonly SemaphoreSlim _writeGate;

    // The store that created the pool and the gate, which only it disposes; this store for that one.
    private readonly SqliteJobStore _owner;

    // The stores of other namespaces over the owner's file, one per namespace, shared by all of them.
    private readonly ConcurrentDictionary<string, SqliteJobStore> _namespaces;

    // Never completes: the store pushes no notifications.
    private readonly Task _noNotification = new TaskCompletionSource().Task;

    private int _disposed;

    // The full path of the store's database file, as SQLite resolved it; read once, on first need.
    private volatile string? _databaseFile;

    /// <summary>Creates the store for a namespace. Does no I/O: the first call opens the file.</summary>
    /// <param name="connectionString">The Microsoft.Data.Sqlite connection string of the database file.</param>
    /// <param name="options">The store's options.</param>
    /// <param name="timeProvider">The store's clock.</param>
    /// <param name="loggerFactory">Creates the store's logger.</param>
    /// <param name="namespaceName">The namespace the store works in.</param>
    /// <exception cref="ArgumentException">
    /// The connection string is blank, cannot be read or names an in-memory or temporary database, or
    /// <paramref name="namespaceName"/> is not a valid namespace.
    /// </exception>
    /// <exception cref="OptionsValidationException">An option is not valid.</exception>
    public SqliteJobStore(
        string connectionString,
        SqliteStoreOptions options,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        string namespaceName = StoreNamespace.Default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (!TablePrefix.IsValid(options.TablePrefix))
        {
            var value = options.TablePrefix is null ? "null" : $"\"{options.TablePrefix}\"";
            throw new OptionsValidationException(
                nameof(SqliteStoreOptions),
                typeof(SqliteStoreOptions),
                [
                    $"{nameof(SqliteStoreOptions)}.{nameof(SqliteStoreOptions.TablePrefix)} is {value}; {TablePrefix.Rule}. " +
                    $"Set it in UseSqlite to a prefix such as \"{TablePrefix.Default}\", or leave it unset for the default.",
                ]);
        }

        // Parsing does no I/O. The connection string is never echoed: it may carry a password.
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (IsPrivateDatabase(builder))
        {
            throw new ArgumentException(
                "The SQLite store needs a database file, but the connection string names an in-memory or temporary " +
                "database, which every connection would open as a new, empty database of its own. Set Data Source to the " +
                "path of a file.",
                nameof(connectionString));
        }

        builder.ForeignKeys = true;
        _connectionString = builder.ToString();
        _migrationConnectionString = new SqliteConnectionStringBuilder(_connectionString) { Pooling = false }.ToString();
        _tablePrefix = options.TablePrefix;
        _sql = new SqliteStoreSql(_tablePrefix);
        _timeProvider = timeProvider;
        _logger = loggerFactory.CreateLogger<SqliteJobStore>();
        _namespace = namespaceName;
        _writeGate = new SemaphoreSlim(1, 1);
        _owner = this;
        _namespaces = new ConcurrentDictionary<string, SqliteJobStore>(StringComparer.Ordinal);
    }

    /// <summary>A store of another namespace that shares the owner's statements, file, pool and write gate.</summary>
    private SqliteJobStore(SqliteJobStore owner, string namespaceName)
    {
        _connectionString = owner._connectionString;
        _migrationConnectionString = owner._migrationConnectionString;
        _tablePrefix = owner._tablePrefix;
        _sql = owner._sql;
        _timeProvider = owner._timeProvider;
        _logger = owner._logger;
        _namespace = namespaceName;
        _writeGate = owner._writeGate;
        _owner = owner;
        _namespaces = owner._namespaces;
    }

    /// <summary>
    /// The store of <paramref name="namespaceName"/> over this store's file, pool and write gate: this store for its
    /// own namespace, and the same store on every call for another. Does no I/O. The store returned owns nothing:
    /// disposing it does nothing, and it works until the store this one was created from is disposed.
    /// </summary>
    /// <param name="namespaceName">The namespace.</param>
    /// <exception cref="ArgumentException"><paramref name="namespaceName"/> is not a valid namespace.</exception>
    internal SqliteJobStore ForNamespace(string namespaceName)
    {
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (string.Equals(namespaceName, _namespace, StringComparison.Ordinal))
        {
            return this;
        }

        return string.Equals(namespaceName, _owner._namespace, StringComparison.Ordinal)
            ? _owner
            : _namespaces.GetOrAdd(namespaceName, static (name, owner) => new SqliteJobStore(owner, name), _owner);
    }

    /// <inheritdoc/>
    /// <remarks>The store's clock is the <see cref="TimeProvider"/> it was given; reading it touches no file.</remarks>
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Now());
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <see cref="StoreSchema.MigrationScript"/> names the <see cref="BellhopSchema.GetScript"/> call that gives the SQL
    /// from the stored version, for this store's table prefix.
    /// </remarks>
    public async Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int stored;
        await using (var connection = await OpenConnectionAsync(ct).ConfigureAwait(false))
        {
            stored = await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false);
        }

        var script = string.Create(
            CultureInfo.InvariantCulture,
            $"BellhopSchema.GetScript(\"{BellhopSchema.Sqlite}\", fromVersion: {stored}, tablePrefix: \"{_tablePrefix}\") in the Bellhop.Sqlite package");
        return new StoreSchema(stored, EmbeddedMigrations.ExpectedVersion, script, minimumVersion: 1);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The migration lock is SQLite's write lock: each migration runs in a write transaction (<c>BEGIN IMMEDIATE</c>) of
    /// its own on a connection that is never pooled, reads the stored version again inside it, applies itself only when
    /// still missing, stamps its version and commits. A second migrator waits for the lock, then finds the version
    /// stamped and applies nothing. A process that dies, or a connection closed, releases the lock and rolls back what
    /// it had not committed.
    /// </para>
    /// <para>
    /// The call first turns on write-ahead logging, which stays set in the file. A schema already current takes no
    /// write lock.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = new SqliteConnection(_migrationConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // Turning on write-ahead logging needs the file to itself, so it waits for the write lock as a migration does.
        var waitLogged = await RunUnderMigrationLockAsync(connection, SqliteStoreSql.WriteAheadLogging, waitLogged: false, ct)
            .ConfigureAwait(false);

        var stored = await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false);
        var applied = new List<SchemaMigration>();
        foreach (var migration in EmbeddedMigrations.After(stored))
        {
            waitLogged = await RunUnderMigrationLockAsync(connection, SqliteStoreSql.BeginImmediate, waitLogged, ct)
                .ConfigureAwait(false);

            // A failure leaves the transaction open; closing the connection, which is not pooled, rolls it back.
            if (await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false) < migration.Version)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = migration.Render(_tablePrefix);

                // A migration may rewrite large tables: it runs until it ends.
                command.CommandTimeout = 0;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                applied.Add(new SchemaMigration(migration.Version, migration.Description));
            }

            await ExecuteAsync(connection, SqliteStoreSql.Commit, ct).ConfigureAwait(false);
        }

        return applied;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Transactional enqueue, through a <see cref="SqliteTransaction"/> on the store's own database file; results, kept
    /// on the job's row; and namespaces, a column of each row that has one. No push notifications: an idle node polls.
    /// </remarks>
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(
            StoreCapabilities.TransactionalEnqueue | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
    }

    /// <inheritdoc/>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    /// <remarks>This store pushes no notifications, so the wait ends only when <paramref name="ct"/> is cancelled.</remarks>
    public Task WaitForWorkAsync(CancellationToken ct) => _noNotification.WaitAsync(ct);

    /// <inheritdoc/>
    public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task RecordNodeStoppedAsync(string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<long> CountAsync(string index, string value, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <inheritdoc/>
    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
        throw new NotImplementedException(NotYetImplemented);

    /// <summary>
    /// Releases the store's pooled connections, and with them the file, for it and every store <see cref="ForNamespace"/>
    /// gave. Every call after the first does nothing, and so does every call on a store <see cref="ForNamespace"/> gave.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (_owner != this || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Closes the idle connections of this connection string; one in use is closed when it is returned.
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        _writeGate.Dispose();
    }

    /// <summary>The store's time: its clock read once, with a zero offset.</summary>
    private DateTimeOffset Now() => _timeProvider.GetUtcNow().ToUniversalTime();

    /// <summary>Opens a connection from the store's pool, with foreign keys on.</summary>
    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Runs one write: under the owner's write gate, in a write transaction (<c>BEGIN IMMEDIATE</c>) on a pooled
    /// connection, with the store's time read once after the transaction began. Commits when <paramref name="write"/>
    /// returns; rolls back when it throws.
    /// </summary>
    /// <remarks>
    /// The write lock is the correctness: what <paramref name="write"/> reads cannot change before it commits. While
    /// another connection holds the lock, such as the application's transaction of a transactional enqueue, beginning
    /// waits for it up to the connection's command timeout, then fails with SQLite's busy error.
    /// </remarks>
    private async Task<T> WriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, DateTimeOffset, Task<T>> write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction(deferred: false);
            var result = await write(connection, transaction, Now()).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Runs a read of one statement, or of statements that need no common snapshot, on a pooled connection.</summary>
    private async Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await read(connection).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a read of several statements that must see one snapshot, in a deferred (read) transaction on a pooled
    /// connection. It takes no write lock, so it runs beside the writer.
    /// </summary>
    private async Task<T> ReadSnapshotAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var result = await read(connection, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Runs a statement of a migration that needs SQLite's write lock (beginning its write transaction, or turning on
    /// write-ahead logging), waiting for the lock for as long as it takes, or until <paramref name="ct"/> is cancelled.
    /// Logs once per call, when another connection holds the lock.
    /// </summary>
    /// <returns>Whether the wait was logged, by this attempt or an earlier one of the call.</returns>
    private async Task<bool> RunUnderMigrationLockAsync(SqliteConnection connection, string sql, bool waitLogged, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = MigrationLockAttemptSeconds;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return waitLogged;
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == SqliteBusy)
            {
                if (!waitLogged)
                {
                    SqliteLog.MigrationLockWaiting(_logger, _tablePrefix);
                    waitLogged = true;
                }
            }
        }
    }

    /// <summary>The stored schema version; 0 when the version table does not exist yet.</summary>
    private async Task<int> ReadStoredVersionAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = SqliteStoreSql.TableExists;
            Add(exists.Parameters, "name", SqliteType.Text, _sql.StoreStateTableName);
            if (!await ReadSingleAsync(exists, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false))
            {
                return 0;
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = _sql.StoredVersion;
        return await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
    }

    /// <summary>Issues the next value of a counter of <see cref="SqliteStoreSql"/>, inside the caller's write transaction.</summary>
    private async Task<long> NextCounterAsync(SqliteConnection connection, SqliteTransaction transaction, string counter, CancellationToken ct)
    {
        await using var command = Command(_sql.NextCounter, connection, transaction);
        Add(command.Parameters, "counter", SqliteType.Text, counter);
        return await ReadSingleAsync(command, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A command on the caller's connection and transaction, with the store's namespace as <c>@namespace</c>, so no
    /// statement can run without it. A statement that does not name it ignores it.
    /// </summary>
    private SqliteCommand Command(string sql, SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        Add(command.Parameters, "namespace", SqliteType.Text, _namespace);
        return command;
    }

    /// <summary>Adds a parameter, named without its prefix (the statement writes <c>@name</c>); null is SQL NULL.</summary>
    private static void Add(SqliteParameterCollection parameters, string name, SqliteType type, object? value) =>
        parameters.Add(new SqliteParameter(name, type) { Value = value ?? DBNull.Value });

    /// <summary>Adds a time as UTC ticks, the form every time column keeps.</summary>
    private static void AddTime(SqliteParameterCollection parameters, string name, DateTimeOffset? time) =>
        Add(parameters, name, SqliteType.Integer, time?.UtcTicks);

    /// <summary>Adds a duration as ticks, the form every duration column keeps.</summary>
    private static void AddDuration(SqliteParameterCollection parameters, string name, TimeSpan? duration) =>
        Add(parameters, name, SqliteType.Integer, duration?.Ticks);

    /// <summary>Adds a boolean as 0 or 1.</summary>
    private static void AddFlag(SqliteParameterCollection parameters, string name, bool? value) =>
        Add(parameters, name, SqliteType.Integer, value is { } flag ? (flag ? 1L : 0L) : null);

    private static async Task<T> ReadSingleAsync<T>(SqliteCommand command, Func<SqliteDataReader, T> read, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "A statement of the Bellhop SQLite store returned no row where it always returns one; the tables may " +
                "have been changed by hand.");
        }

        return read(reader);
    }

    private static async Task<IReadOnlyList<T>> ReadAllAsync<T>(SqliteCommand command, Func<SqliteDataReader, T> read, CancellationToken ct)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private static string? ReadText(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>Reads a time column: UTC ticks.</summary>
    private static DateTimeOffset ReadTime(SqliteDataReader reader, int ordinal) => new(reader.GetInt64(ordinal), TimeSpan.Zero);

    private static DateTimeOffset? ReadOptionalTime(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ReadTime(reader, ordinal);

    /// <summary>Reads a duration column: ticks.</summary>
    private static TimeSpan ReadDuration(SqliteDataReader reader, int ordinal) => TimeSpan.FromTicks(reader.GetInt64(ordinal));

    /// <summary>
    /// The connection of the application's transaction, once the store can write through it: a
    /// <see cref="SqliteTransaction"/> still open, on an open connection to the store's own database file. Checks touch
    /// no Bellhop table, so a refusal leaves the transaction usable.
    /// </summary>
    /// <exception cref="ArgumentException">The store cannot write through the transaction; nothing was written.</exception>
    private async Task<SqliteConnection> RequireStoreTransactionAsync(DbTransaction transaction, CancellationToken ct)
    {
        if (transaction is not SqliteTransaction sqlite)
        {
            throw new ArgumentException(
                $"The transaction is a {transaction.GetType().FullName}, but the SQLite store writes only through a " +
                $"{nameof(SqliteTransaction)} on a connection to its own database file, so nothing was written.",
                nameof(transaction));
        }

        // Microsoft.Data.Sqlite drops a transaction's connection once it is committed, rolled back or disposed.
        if (sqlite.Connection is not { } connection)
        {
            throw new ArgumentException(
                "The transaction has completed: it was committed, rolled back or disposed, so the job cannot be created " +
                "in it, and nothing was written. Create the job in a transaction that is still open.",
                nameof(transaction));
        }

        if (connection.State != ConnectionState.Open)
        {
            throw new ArgumentException(
                $"The transaction's connection is {connection.State}, not open, so the job cannot be created in it, and " +
                "nothing was written.",
                nameof(transaction));
        }

        var ours = _databaseFile;
        if (ours is null)
        {
            await using var own = await OpenConnectionAsync(ct).ConfigureAwait(false);
            ours = own.DataSource;
            _databaseFile = ours;
        }

        if (!string.Equals(connection.DataSource, ours, FileNameComparison))
        {
            throw new ArgumentException(
                "The transaction is on a connection to a different database file than the SQLite store's, so a job " +
                "created in it would never reach the store's workers, and nothing was written. Create the job in a " +
                "transaction on the store's own database file, or leave the transaction out.",
                nameof(transaction));
        }

        return connection;
    }

    // Open connections report the database's full path, as SQLite resolved it. Windows and macOS file systems ignore case.
    private static StringComparison FileNameComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Whether the connection string names a database private to each connection: in memory, or the temporary one an
    /// empty Data Source opens. Every pooled connection would see a different, empty database.
    /// </summary>
    private static bool IsPrivateDatabase(SqliteConnectionStringBuilder builder)
    {
        var dataSource = builder.DataSource.Trim();
        return builder.Mode == SqliteOpenMode.Memory
            || dataSource.Length == 0
            || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            || (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && (dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
                    || dataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool TryParseId(JobId jobId, out long id)
    {
        id = 0;
        return jobId.Value.Length == IdLength
            && long.TryParse(jobId.Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>A job's id as this store presents it: the row's id as 19 digits.</summary>
    private static JobId ToJobId(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));

    /// <summary>A batch's id as this store presents it: the row's id as 19 digits, as a job's.</summary>
    private static string ToBatchId(long id) => id.ToString("D19", CultureInfo.InvariantCulture);

    private static bool TryParseBatchId(string batchId, out long id)
    {
        id = 0;
        return batchId.Length == IdLength && long.TryParse(batchId, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>The row id of a job this store read: its ids are always 19 digits.</summary>
    private static long ToId(JobId jobId) =>
        TryParseId(jobId, out var id) ? id : throw new InvalidOperationException($"The job id {jobId} is not one this store writes.");
}
