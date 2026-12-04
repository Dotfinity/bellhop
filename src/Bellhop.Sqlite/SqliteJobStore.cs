using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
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
/// Job ids are the rows' AUTOINCREMENT ids written as 19 digits, so their ordinal order is creation order and no
/// committed id is reused, even after its job is deleted; an id in any other form names no job here. AUTOINCREMENT's
/// sequence rolls back with a transaction, so an id drawn in a transaction that rolls back may be drawn again: see
/// <see cref="CreateJobInTransactionAsync"/>. Lease tokens come from a counter and are never issued twice.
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

    // How long one attempt at SQLite's write lock waits, in seconds, the least Microsoft.Data.Sqlite's busy handling
    // takes. It waits synchronously and ignores ct, so the attempts are kept short and ct is checked between them.
    private const int WriteLockAttemptSeconds = 1;

    // The savepoint a transactional enqueue writes its job under, in the application's transaction.
    private const string CreateJobSavepoint = "bellhop_create_job";

    // Pooled, with foreign keys on, which the schema's ON DELETE CASCADE needs.
    private readonly string _connectionString;

    // The same, never pooled: a migration's connection is closed when it ends, which rolls back what it left open.
    private readonly string _migrationConnectionString;

    private readonly string _tablePrefix;
    private readonly SqliteStoreSql _sql;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly string _namespace;

    // The notification lease, rules, deliveries and evaluations: the whole store's, shared with every namespace's store.
    private readonly SqliteAlertsStore _alerts;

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
    /// The connection string is blank, cannot be read, names an in-memory or temporary database or opens the file
    /// read-only, or <paramref name="namespaceName"/> is not a valid namespace.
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

        if (IsReadOnly(builder))
        {
            throw new ArgumentException(
                "The SQLite store writes to its database file, but the connection string opens it read-only. Leave Mode " +
                "unset or set it to ReadWriteCreate or ReadWrite, and give a file: URI no mode=ro.",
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
        _alerts = new SqliteAlertsStore(this, _sql, _tablePrefix, _logger);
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
        _alerts = owner._alerts;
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
        // The API key statements need version 2's table, every running node writes a sample to version 3's every
        // interval, and the launch statements need version 4's, so a node never runs on an older version. Version 5 only
        // adds an index: on 4 retention finds the same jobs, reading more of the table.
        return new StoreSchema(stored, EmbeddedMigrations.ExpectedVersion, script, minimumVersion: 4);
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
    /// The call first turns on write-ahead logging, which stays set in the file, and fails when SQLite cannot turn it on.
    /// A schema already current takes no write lock.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Write-ahead logging could not be turned on for the file, as on a file system that cannot share its index between
    /// connections; nothing was migrated.
    /// </exception>
    public async Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await using var connection = new SqliteConnection(_migrationConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // Logged once per call, when another connection holds the lock the migration waits for.
        var waitLogged = false;
        void LogWait()
        {
            if (!waitLogged)
            {
                SqliteLog.MigrationLockWaiting(_logger, _tablePrefix);
                waitLogged = true;
            }
        }

        // Turning on write-ahead logging needs the file to itself, so it waits for the write lock as a migration does.
        // SQLite answers with the journal mode now in force, which stays as it was where the file system cannot share
        // the log's index between connections.
        var journalMode = TakeWriteLock(connection, static c => EnableWriteAheadLogging(c), attempts: 0, LogWait, ct);
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Write-ahead logging could not be enabled for the SQLite database file: its journal mode stayed " +
                $"\"{journalMode}\". The SQLite store needs it so reads run beside the write in progress; keep the file on " +
                "a local file system that supports it. Nothing was migrated.");
        }

        var stored = await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false);
        var applied = new List<SchemaMigration>();
        foreach (var migration in EmbeddedMigrations.After(stored))
        {
            TakeWriteLock(connection, static c => Execute(c, SqliteStoreSql.BeginImmediate), attempts: 0, LogWait, ct);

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
    /// <remarks>
    /// One write transaction. The unique index refuses a second active job with the key; the holder is then read in the
    /// same transaction, which no other write can change in between.
    /// </remarks>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(scope => CreateAsync(scope, job, node, ct), ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The transaction must be a <see cref="SqliteTransaction"/> whose open connection is on the store's own database
    /// file, compared by the full path SQLite resolved: another path to the same file, through a symbolic link, a
    /// substituted drive or a short 8.3 name, is refused. The job is written by the statements
    /// <see cref="CreateJobAsync"/> runs, on that connection and in that transaction, without the store's write gate: the
    /// transaction may already hold SQLite's write lock, which a write waiting on the gate would wait for in turn.
    /// </para>
    /// <para>
    /// The transaction must be a write transaction, as Microsoft.Data.Sqlite's <c>BeginTransaction()</c> begins by
    /// default (<c>BEGIN IMMEDIATE</c>). A deferred one that has read before the call cannot write once the store has
    /// committed a write since that read: SQLite refuses the write with its stale-snapshot busy error, and the call fails.
    /// </para>
    /// <para>
    /// The job id returned names the job only once the transaction commits. When the transaction rolls back, the id
    /// names nothing, and SQLite may give it to the next job created.
    /// </para>
    /// <para>
    /// The statements run under a savepoint of the application's transaction: when one fails, or the call is cancelled,
    /// the transaction is rolled back to before the job, and keeps everything else the application wrote in it.
    /// </para>
    /// <para>
    /// The job's times are the store's clock at the call, not at the commit, which is when workers first see the job.
    /// </para>
    /// </remarks>
    public async Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(transaction);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var connection = await RequireStoreTransactionAsync(transaction, ct).ConfigureAwait(false);
        var sqlite = (SqliteTransaction)transaction;

        // The job is several statements: a failure or a cancellation between them must not leave part of a job in the
        // application's transaction, which the application may still commit.
        sqlite.Save(CreateJobSavepoint);
        try
        {
            var created = await CreateAsync(new Scope(this, connection, sqlite, Now()), job, node, ct).ConfigureAwait(false);
            sqlite.Release(CreateJobSavepoint);
            return created;
        }
        catch (Exception failure)
        {
            try
            {
                sqlite.Rollback(CreateJobSavepoint);
                sqlite.Release(CreateJobSavepoint);
            }
            catch (SqliteException rollbackFailure)
            {
                throw new AggregateException(
                    "Creating the job failed, and so did rolling the application's transaction back to before it: the " +
                    "transaction may hold part of the job, so roll it back rather than commit it.",
                    failure,
                    rollbackFailure);
            }

            throw;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction of a fixed number of statements, however many jobs the call has: the jobs' enqueue orders
    /// are drawn by one, every job is stored by one more from a single JSON array parameter, unless the unique index
    /// refuses its key, and their history and index entries by two more; when the index refused any, the jobs holding
    /// those keys are read by one more. A job under <see cref="DuplicatePolicy.Error"/> whose key is held fails the whole
    /// call, and the transaction rolls back, so nothing is written.
    /// </remarks>
    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        JobTransition.RequireNode(node, nameof(node));
        NewJob.RequireBulkEnqueue(jobs, nameof(jobs));
        ct.ThrowIfCancellationRequested();
        if (jobs.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<JobCreation>>([]);
        }

        return WriteAsync<IReadOnlyList<JobCreation>>(async scope =>
        {
            // Every job draws its enqueue order, a refused one too, so each row the insert returns maps to its position.
            var first = await NextCounterAsync(scope, SqliteStoreSql.EnqueueOrderCounter, jobs.Count, ct).ConfigureAwait(false) - jobs.Count + 1;
            var array = SqliteJson.Write(writer =>
            {
                writer.WriteStartArray();
                for (var position = 0; position < jobs.Count; position++)
                {
                    WriteBulkJob(writer, jobs[position], first + position);
                }

                writer.WriteEndArray();
            });

            IReadOnlyList<(long Id, long Order)> rows;
            await using (var insert = scope.Command(_sql.InsertJobs))
            {
                Add(insert.Parameters, "jobs", SqliteType.Text, array);
                rows = await ReadAllAsync(insert, static r => (r.GetInt64(0), r.GetInt64(1)), ct).ConfigureAwait(false);
            }

            var created = new long?[jobs.Count];
            foreach (var (id, order) in rows)
            {
                created[(int)(order - first)] = id;
            }

            if (rows.Count > 0)
            {
                await RecordCreatedAsync(scope, [.. rows.Select(static r => r.Id)], JobTransitionReason.Created, node, ct).ConfigureAwait(false);
            }

            // The unique index refused the other jobs' keys: the active jobs holding them are read in the same
            // transaction, which no other write can change in between.
            var holders = new Dictionary<string, long>(StringComparer.Ordinal);
            if (rows.Count < jobs.Count)
            {
                var refused = Enumerable.Range(0, jobs.Count).Where(i => created[i] is null).Select(i => jobs[i].UniqueKey);
                await using var find = scope.Command(_sql.FindHolders);
                Add(find.Parameters, "keys", SqliteType.Text, SqliteJson.Strings(refused));
                foreach (var (key, holder) in await ReadAllAsync(find, static r => (r.GetString(0), r.GetInt64(1)), ct).ConfigureAwait(false))
                {
                    holders[key] = holder;
                }
            }

            var creations = new JobCreation[jobs.Count];
            for (var i = 0; i < jobs.Count; i++)
            {
                if (created[i] is { } id)
                {
                    creations[i] = new JobCreation(ToJobId(id), JobCreationOutcome.Created);
                    continue;
                }

                var job = jobs[i];
                if (job.UniqueKey is not { } key || !holders.TryGetValue(key, out var holder))
                {
                    throw new InvalidOperationException(
                        "The Bellhop SQLite store's unique index refused a job whose key no active job holds; the tables may have been changed by hand.");
                }

                // Thrown from the write, which then rolls back: nothing of the call is kept.
                if (job.DuplicatePolicy == DuplicatePolicy.Error)
                {
                    throw new DuplicateJobException(job.Name, key, ToJobId(holder));
                }

                creations[i] = new JobCreation(ToJobId(holder), JobCreationOutcome.Duplicate);
            }

            return creations;
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetJob, connection);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            return await ReadFirstAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lookAhead, TimeSpan.Zero);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            IReadOnlyList<(long Id, JobState State)> due;
            await using (var command = scope.Command(_sql.GetDueJobs))
            {
                Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
                due = await ReadAllAsync(command, static r => (r.GetInt64(0), (JobState)r.GetInt32(1)), ct).ConfigureAwait(false);
            }

            var promoted = new List<JobId>(due.Count);
            foreach (var (id, state) in due)
            {
                if (await MoveAsync(scope, id, state, JobState.Enqueued, JobTransitionReason.Promoted, node, ct).ConfigureAwait(false) is { } job)
                {
                    promoted.Add(job.Id);
                }
            }

            (long? Scheduled, long? Retry) next;
            await using (var command = scope.Command(_sql.GetNextDueTimes))
            {
                var now = scope.Now;
                AddTime(command.Parameters, "until", lookAhead >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + lookAhead);
                next = await ReadSingleAsync(
                    command, static r => (r.IsDBNull(0) ? (long?)null : r.GetInt64(0), r.IsDBNull(1) ? (long?)null : r.GetInt64(1)), ct)
                    .ConfigureAwait(false);
            }

            long? nextDue = next.Retry is null || next.Scheduled < next.Retry ? next.Scheduled : next.Retry;
            return new JobPromotion(promoted, nextDue is { } ticks ? TimeSpan.FromTicks(ticks - scope.Now.UtcTicks) : null);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A claim first asks, with one indexed read beside any writer, whether a job of its names waits in one of its
    /// queues that admits claims, and takes the write lock only when one does: so an idle node's poll is one light read,
    /// and a claim never waits for an application's transaction that holds the write lock. In the write transaction the
    /// queues' controls and the throttles are judged, the candidate picked and claimed, and its start recorded; no other
    /// write can come between.
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();
        RequireLeaseFits(Now(), claim.LeaseDuration, nameof(claim));

        var queues = SqliteJson.Strings(claim.Queues);
        var names = SqliteJson.Strings(claim.Names);
        var waiting = await ReadAsync(async connection =>
        {
            await using var probe = Command(_sql.HasClaimableJob, connection);
            Add(probe.Parameters, "queues", SqliteType.Text, queues);
            Add(probe.Parameters, "names", SqliteType.Text, names);
            return await ReadSingleAsync(probe, static r => r.GetBoolean(0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        if (!waiting)
        {
            return null;
        }

        return await WriteAsync(async scope =>
        {
            RequireLeaseFits(scope.Now, claim.LeaseDuration, nameof(claim));
            long? candidate;
            await using (var command = scope.Command(_sql.ClaimCandidate))
            {
                Add(command.Parameters, "queues", SqliteType.Text, queues);
                Add(command.Parameters, "names", SqliteType.Text, names);
                Add(command.Parameters, "node", SqliteType.Text, claim.Node);
                Add(command.Parameters, "long_running_limit", SqliteType.Integer, claim.LongRunningLimit);
                candidate = await ReadFirstValueAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            return candidate is { } id ? await TakeAsync(scope, id, claim.Node, claim.LeaseDuration, ct).ConfigureAwait(false) : null;
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult<DateTimeOffset?>(null);
        }

        return WriteAsync(async scope =>
        {
            RequireLeaseFits(scope.Now, leaseDuration, nameof(leaseDuration));
            await using var command = scope.Command(_sql.RenewLease);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            Add(command.Parameters, "lease_token", SqliteType.Text, leaseToken);
            AddTime(command.Parameters, "lease_expires_at", scope.Now + leaseDuration);
            return await ReadFirstValueAsync(command, static r => ReadTime(r, 0), ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction: the mark, the resolution of the job's continuations, and the move of its batch with the
    /// batch continuations that releases.
    /// </remarks>
    public Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        SucceedAsync(jobId, leaseToken, node, parameters, result: null, ct);

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, with the result written by the same statement as the mark.</remarks>
    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        return SucceedAsync(jobId, leaseToken, node, parameters, result, ct);
    }

    /// <inheritdoc/>
    public async Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetJobResult, connection);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            return await ReadFirstAsync(
                command,
                static r => r.IsDBNull(1) ? null : r.IsDBNull(0) ? StoredResult.Dropped(r.GetInt64(1)) : StoredResult.Of(r.GetString(0)),
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one write transaction; a retry resolves nothing.</remarks>
    public Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentNullException.ThrowIfNull(failure);
        if (retryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryDelay), retryDelay, "A retry delay must not be negative.");
        }

        if (reason is not (JobTransitionReason.Failed or JobTransitionReason.AttemptsExhausted or JobTransitionReason.RetryDeclined
            or JobTransitionReason.PermanentFailure or JobTransitionReason.Timeout or JobTransitionReason.InlineFailure))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not one that ends a failed attempt.");
        }

        var parametersJson = ParametersJson(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult<ResolvedContinuations?>(null);
        }

        return WriteAsync<ResolvedContinuations?>(async scope =>
        {
            DateTimeOffset? retryAt = null;
            if (retryDelay is { } delay)
            {
                if (delay > DateTimeOffset.MaxValue - scope.Now)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(retryDelay), retryDelay, "The store's time plus the retry delay is not a representable time.");
                }

                retryAt = scope.Now + delay;
            }

            (JobState State, int Attempt)? marked;
            await using (var command = scope.Command(_sql.MarkJobFailed))
            {
                var p = command.Parameters;
                Add(p, "id", SqliteType.Integer, id);
                Add(p, "lease_token", SqliteType.Text, leaseToken);
                AddTime(p, "retry_at", retryAt);
                Add(p, "reason", SqliteType.Integer, (int)reason);
                Add(p, "parameters", SqliteType.Text, parametersJson);
                marked = await ReadFirstValueAsync(command, static r => ((JobState)r.GetInt32(1), r.GetInt32(2)), ct).ConfigureAwait(false);
            }

            if (marked is not { } done)
            {
                return null;
            }

            await RecordTransitionAsync(scope, id, JobState.Processing, done.State, reason, node, ct, failure, attempt: done.Attempt).ConfigureAwait(false);
            await RecordOutcomeAsync(scope, id, ct).ConfigureAwait(false);
            return await ResolveAsync(scope, [id], node, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        var history = await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetJobHistory, connection);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            return await ReadAllAsync(command, ReadTransition, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return history.Count == 0 ? null : history;
    }

    /// <inheritdoc/>
    /// <remarks>One write transaction: the moves, then the resolution of the continuations and batches of the jobs it dead-lettered or cancelled.</remarks>
    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            IReadOnlyList<long> expired;
            await using (var command = scope.Command(_sql.GetExpiredLeases))
            {
                Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
                expired = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            var moved = new List<JobInfo>(expired.Count);
            foreach (var id in expired)
            {
                JobInfo? job;
                await using (var command = scope.Command(_sql.RecoverLease))
                {
                    Add(command.Parameters, "id", SqliteType.Integer, id);
                    Add(command.Parameters, "enqueue_order", SqliteType.Integer,
                        await NextCounterAsync(scope, SqliteStoreSql.EnqueueOrderCounter, 1, ct).ConfigureAwait(false));
                    job = await ReadFirstAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
                }

                if (job is null)
                {
                    continue;
                }

                await RecordTransitionAsync(scope, id, JobState.Processing, job.State, JobTransitionReason.Interrupted, node, ct).ConfigureAwait(false);
                await RecordOutcomeAsync(scope, id, ct).ConfigureAwait(false);
                moved.Add(job);
            }

            var finished = moved.Where(static job => job.State != JobState.Enqueued).Select(static job => ToId(job.Id)).ToArray();
            var continuations = finished.Length > 0
                ? await ResolveAsync(scope, finished, node, ct).ConfigureAwait(false)
                : ResolvedContinuations.None;
            return new LeaseRecovery(moved, continuations);
        }, ct);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult(false);
        }

        return WriteAsync(async scope =>
        {
            bool released;
            await using (var command = scope.Command(_sql.ReleaseJob))
            {
                Add(command.Parameters, "id", SqliteType.Integer, id);
                Add(command.Parameters, "lease_token", SqliteType.Text, leaseToken);
                Add(command.Parameters, "enqueue_order", SqliteType.Integer,
                    await NextCounterAsync(scope, SqliteStoreSql.EnqueueOrderCounter, 1, ct).ConfigureAwait(false));
                released = (await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false)).Count == 1;
            }

            if (released)
            {
                await RecordTransitionAsync(scope, id, JobState.Processing, JobState.Enqueued, JobTransitionReason.Shutdown, node, ct).ConfigureAwait(false);
            }

            return released;
        }, ct);
    }

    /// <inheritdoc/>
    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult<JobCancellation?>(null);
        }

        return WriteAsync(scope => CancelAsync(scope, id, node, JobTransitionReason.Cancelled, onlyState: null, ct), ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetCancellationRequests, connection);
            Add(command.Parameters, "node", SqliteType.Text, node);
            return await ReadAllAsync(command, static r => ToJobId(r.GetInt64(0)), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one write transaction.</remarks>
    public Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var parametersJson = ParametersJson(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult<ResolvedContinuations?>(null);
        }

        return WriteAsync<ResolvedContinuations?>(async scope =>
        {
            await using (var command = scope.Command(_sql.MarkJobCancelled))
            {
                Add(command.Parameters, "id", SqliteType.Integer, id);
                Add(command.Parameters, "lease_token", SqliteType.Text, leaseToken);
                Add(command.Parameters, "parameters", SqliteType.Text, parametersJson);
                if ((await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false)).Count == 0)
                {
                    return null;
                }
            }

            await RecordTransitionAsync(scope, id, JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, node, ct, failure).ConfigureAwait(false);
            await RecordOutcomeAsync(scope, id, ct).ConfigureAwait(false);
            return await ResolveAsync(scope, [id], node, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        if (!Enum.IsDefined(detachment))
        {
            throw new ArgumentOutOfRangeException(nameof(detachment), detachment, "The reason is not a defined value.");
        }

        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult(false);
        }

        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.RecordDetachment);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            Add(command.Parameters, "lease_token", SqliteType.Text, leaseToken);
            Add(command.Parameters, "detachment", SqliteType.Integer, (int)detachment);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction reads the job and any other active holder of its key, then requeues it; the unique index
    /// would refuse a requeue whose key another active job holds.
    /// </remarks>
    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        JobRequeue.RequireFinished(requiredState, nameof(requiredState));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult<JobRequeue?>(null);
        }

        return WriteAsync<JobRequeue?>(async scope =>
        {
            if (await GetJobAsync(scope, id, ct).ConfigureAwait(false) is not { } target)
            {
                return null;
            }

            var previous = target.State;
            var stateAllows = requiredState is { } required ? previous == required : JobRequeue.IsFinished(previous);
            if (!stateAllows)
            {
                return new JobRequeue(target, previous, JobRequeueOutcome.StateRefused);
            }

            if (target.UniqueKey is { } key)
            {
                await using var find = scope.Command(_sql.FindOtherHolder);
                Add(find.Parameters, "unique_key", SqliteType.Text, key);
                Add(find.Parameters, "id", SqliteType.Integer, id);
                if (await ReadFirstValueAsync(find, static r => r.GetInt64(0), ct).ConfigureAwait(false) is { } holder)
                {
                    return new JobRequeue(target, previous, JobRequeueOutcome.KeyHeld, ToJobId(holder));
                }
            }

            JobInfo requeued;
            await using (var command = scope.Command(_sql.RequeueJob))
            {
                Add(command.Parameters, "id", SqliteType.Integer, id);
                Add(command.Parameters, "enqueue_order", SqliteType.Integer,
                    await NextCounterAsync(scope, SqliteStoreSql.EnqueueOrderCounter, 1, ct).ConfigureAwait(false));
                requeued = await ReadSingleAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
            }

            await RecordTransitionAsync(scope, id, previous, JobState.Enqueued, JobTransitionReason.Requeued, node, ct).ConfigureAwait(false);
            return new JobRequeue(requeued, previous, JobRequeueOutcome.Requeued);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();
        // Without a tag the cursor is a bound on ids; with one, the entries are walked by their own text.
        long? afterId = query.Tag is null && page.After is { } after ? IdCursor.Above(after) : null;
        return await ReadAsync(async connection =>
        {
            await using var command = Command(
                query.Tag is null ? _sql.QueryDeadLetteredJobs(query, afterId is not null) : _sql.QueryDeadLetteredJobsByTag,
                connection);
            var p = command.Parameters;
            Add(p, "after_id", SqliteType.Integer, afterId);
            Add(p, "after", SqliteType.Text, page.After?.Value);
            Add(p, "names", SqliteType.Text, query.Names is { } names ? SqliteJson.Strings(names) : null);
            Add(p, "queue", SqliteType.Text, query.Queue);
            Add(p, "tag", SqliteType.Text, query.Tag);
            AddTime(p, "from", query.DeadLetteredFrom);
            AddTime(p, "before", query.DeadLetteredBefore);
            Add(p, "size", SqliteType.Integer, page.Size);
            return await ReadAllAsync(command, static r => ToJobId(r.GetInt64(0)), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction: the job is read, and unless it is processing removed with its history, log lines and
    /// index entries; its awaiting continuations are cancelled, and a member's batch is moved, as a member's finish
    /// moves it.
    /// </remarks>
    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult<JobDeletion?>(null);
        }

        return WriteAsync<JobDeletion?>(async scope =>
        {
            if (await GetJobAsync(scope, id, ct).ConfigureAwait(false) is not { } found)
            {
                return null;
            }

            if (found.State == JobState.Processing)
            {
                return new JobDeletion(found);
            }

            await using (var delete = scope.Command(_sql.DeleteJob))
            {
                Add(delete.Parameters, "id", SqliteType.Integer, id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var cancelled = (await CancelOrphansAsync(scope, [id], [], node, ct).ConfigureAwait(false)).Select(static o => o.Job).ToList();
            IReadOnlyList<BatchInfo> batches = [];
            if (BatchRules.IsMember(found.BatchId, found.ContinuationCondition) && TryParseBatchId(found.BatchId!, out var batchId))
            {
                batches = await MoveBatchesAsync(scope, [batchId], node, cancelled, ct).ConfigureAwait(false);
            }

            return new JobDeletion(found, ToResolved(cancelled, batches));
        }, ct);
    }

    /// <inheritdoc/>
    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct)
    {
        RequireQueue(queue);
        ct.ThrowIfCancellationRequested();
        return ChangeQueueAsync(queue, current => (paused, current?.ConcurrencyLimit), ct);
    }

    /// <inheritdoc/>
    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct)
    {
        RequireQueue(queue);
        if (limit is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(limit));
        }

        ct.ThrowIfCancellationRequested();
        return ChangeQueueAsync(queue, current => (current?.IsPaused ?? false, limit), ct);
    }

    /// <inheritdoc/>
    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.SetMaintenance);
            AddFlag(command.Parameters, "maintenance_on", maintenanceOn);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, ct);
    }

    /// <inheritdoc/>
    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ReadSnapshotAsync(async (connection, transaction) =>
        {
            bool maintenanceOn;
            await using (var command = Command(_sql.GetMaintenance, connection, transaction))
            {
                maintenanceOn = await ReadSingleAsync(command, static r => r.GetBoolean(0), ct).ConfigureAwait(false);
            }

            await using var queues = Command(_sql.GetQueues, connection, transaction);
            var settings = await ReadAllAsync(
                queues,
                static r => new QueueSettings { Name = r.GetString(0), IsPaused = r.GetBoolean(1), ConcurrencyLimit = r.IsDBNull(2) ? null : r.GetInt32(2) },
                ct).ConfigureAwait(false);
            return new ProcessingControls { MaintenanceOn = maintenanceOn, Queues = settings };
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>A heartbeat clears the node's stop mark, as the PostgreSQL store's does.</remarks>
    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.RecordHeartbeat);
            Add(command.Parameters, "node", SqliteType.Text, heartbeat.Node);
            Add(command.Parameters, "names", SqliteType.Text, SqliteJson.Strings(heartbeat.Names.Order(StringComparer.Ordinal)));
            Add(command.Parameters, "recurring_jobs", SqliteType.Text, SqliteJson.Map(heartbeat.RecurringJobs));
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>This store returns the oldest jobs first.</remarks>
    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        if (heartbeat.Names.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<JobId>>([]);
        }

        return WriteAsync<IReadOnlyList<JobId>>(async scope =>
        {
            IReadOnlyList<long> parked;
            await using (var command = scope.Command(_sql.GetUnroutableJobs))
            {
                Add(command.Parameters, "names", SqliteType.Text, SqliteJson.Strings(heartbeat.Names));
                Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
                parked = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            var returned = new List<JobId>(parked.Count);
            foreach (var id in parked)
            {
                if (await MoveAsync(scope, id, JobState.Unroutable, JobState.Enqueued, JobTransitionReason.HandlerRegistered, heartbeat.Node, ct)
                    .ConfigureAwait(false) is { } job)
                {
                    returned.Add(job.Id);
                }
            }

            return returned;
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, so no heartbeat is written between the read of the live nodes and the marking: the
    /// marking reads every heartbeat that came before it.
    /// </remarks>
    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(unroutableAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nodeLostAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync<IReadOnlyList<JobInfo>>(async scope =>
        {
            IReadOnlyList<long> stale;
            await using (var command = scope.Command(_sql.GetStaleJobs))
            {
                Add(command.Parameters, "stale_before", SqliteType.Integer, scope.Now.UtcTicks - unroutableAfter.Ticks);
                Add(command.Parameters, "lost_before", SqliteType.Integer, scope.Now.UtcTicks - nodeLostAfter.Ticks);
                Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
                stale = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            var marked = new List<JobInfo>(stale.Count);
            foreach (var id in stale)
            {
                if (await MoveAsync(scope, id, JobState.Enqueued, JobState.Unroutable, JobTransitionReason.Unroutable, node, ct).ConfigureAwait(false) is { } job)
                {
                    marked.Add(job);
                }
            }

            return marked;
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetNodes, connection);
            return await ReadAllAsync(command, ReadNode, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement through the index of nodes by namespace. Node ids are compared by Unicode code point, as SQLite's
    /// BINARY collation orders their UTF-8 bytes.
    /// </remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetNodePage, connection);
            Add(command.Parameters, "after", SqliteType.Text, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadNode, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement: a backward seek of nodes_by_heartbeat.</remarks>
    public async Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetLatestHeartbeat, connection);
            return await ReadSingleAsync(command, static r => ReadOptionalTime(r, 0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement: a skip scan of the samples' primary key, one seek per node and one probe for a sample in the window,
    /// stopping once the page is full, merged with the nodes whose heartbeat is in the window, read through
    /// nodes_by_heartbeat. Node ids are compared by Unicode code point, the byte order of their UTF-8 text.
    /// </remarks>
    public async Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetSeenNodePage, connection);
            AddTime(command.Parameters, "heartbeat_since", heartbeatSince);
            AddTime(command.Parameters, "sample_since", sampleSince);
            Add(command.Parameters, "after", SqliteType.Text, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(
                command,
                static reader => new SeenNode { Node = reader.GetString(0), Record = reader.IsDBNull(3) ? null : ReadNode(reader) },
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = Now();
        var waitingSince = await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetSchedulingLag, connection);
            return await ReadSingleAsync(command, static r => ReadOptionalTime(r, 0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return waitingSince is { } since && now > since ? now - since : TimeSpan.Zero;
    }

    /// <inheritdoc/>
    /// <remarks>A starting node reads the recurring jobs before it migrates, so a file without the table reads none.</remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadAsync<IReadOnlyList<RecurringJobRecord>>(async connection =>
        {
            await using (var exists = connection.CreateCommand())
            {
                exists.CommandText = SqliteStoreSql.TableExists;
                Add(exists.Parameters, "name", SqliteType.Text, _sql.RecurringJobsTableName);
                if (!await ReadSingleAsync(exists, static r => r.GetBoolean(0), ct).ConfigureAwait(false))
                {
                    return [];
                }
            }

            await using var command = Command(_sql.GetRecurringJobs, connection);
            return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobName(name);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetRecurringJob, connection);
            Add(command.Parameters, "name", SqliteType.Text, name);
            return await ReadFirstAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement through the index of recurring jobs by namespace and name. Names are compared by Unicode code point,
    /// as SQLite's BINARY collation orders their UTF-8 bytes.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobPage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetRecurringJobPage, connection);
            Add(command.Parameters, "after", SqliteType.Text, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, so an occurrence left waiting by a trigger that landed after the name's removal is
    /// skipped in the same step as the add. Recurring job names are unique across the store: a name another namespace
    /// holds is refused with an <see cref="InvalidOperationException"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another namespace holds the recurring job's name.</exception>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            int added;
            await using (var command = scope.Command(_sql.AddRecurringJob))
            {
                AddRecurringJob(command.Parameters, job);
                Add(command.Parameters, "version", SqliteType.Integer,
                    await NextCounterAsync(scope, SqliteStoreSql.RecurringVersionsCounter, 1, ct).ConfigureAwait(false));
                added = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (added == 0)
            {
                await using var holder = scope.Command(_sql.RecurringJobNamespace);
                Add(holder.Parameters, "name", SqliteType.Text, job.Name);
                if (await holder.ExecuteScalarAsync(ct).ConfigureAwait(false) is string held &&
                    !string.Equals(held, _namespace, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The recurring job \"{job.Name}\" cannot be added: recurring job names are unique across the store, and " +
                        "another application's namespace holds this one. Give the recurring job another name.");
                }

                return false;
            }

            await SkipWaitingAsync(scope, job.Name, RecurringOccurrenceSkipReason.Removed, int.MaxValue, ct).ConfigureAwait(false);
            return true;
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, so the decisions for one name are made one after another. Only the occurrences that can be
    /// in the way are read: the waiting ones, and the started ones whose job is still active.
    /// </remarks>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(scope => DecideAsync(scope, occurrence, node, ct), ct);
    }

    /// <inheritdoc/>
    /// <remarks>This store goes through the names with a waiting occurrence in name order, in one write transaction.</remarks>
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync<IReadOnlyList<OccurrenceDecision>>(async scope =>
        {
            IReadOnlyList<string> names;
            await using (var command = scope.Command(_sql.GetNamesWithWaitingOccurrences))
            {
                names = await ReadAllAsync(command, static r => r.GetString(0), ct).ConfigureAwait(false);
            }

            var decisions = new List<OccurrenceDecision>();
            foreach (var name in names)
            {
                if (decisions.Count == maxCount)
                {
                    break;
                }

                bool exists;
                await using (var command = scope.Command(_sql.RecurringJobExists))
                {
                    Add(command.Parameters, "name", SqliteType.Text, name);
                    exists = await ReadSingleAsync(command, static r => r.GetBoolean(0), ct).ConfigureAwait(false);
                }

                if (!exists)
                {
                    var skipped = await SkipWaitingAsync(scope, name, RecurringOccurrenceSkipReason.Removed, maxCount - decisions.Count, ct).ConfigureAwait(false);
                    decisions.AddRange(skipped.Select(static o => new OccurrenceDecision(o, job: null, cancellations: [])));
                }
                else if (await StartTurnAsync(scope, name, node, ct).ConfigureAwait(false) is { } started)
                {
                    decisions.Add(started);
                }
            }

            return decisions;
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetOccurrences, connection);
            Add(command.Parameters, "name", SqliteType.Text, recurringJobName);
            return await ReadAllAsync(
                command,
                r => Occurrence(
                    r.GetInt64(0),
                    recurringJobName,
                    (RecurringOccurrenceState)r.GetInt32(1),
                    ReadTime(r, 2),
                    r.IsDBNull(3) ? null : ToJobId(r.GetInt64(3)),
                    r.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)r.GetInt32(4)),
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, so one consistent read of the occurrences, their jobs and the jobs' histories.</remarks>
    public async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetLatestOccurrences, connection);
            Add(command.Parameters, "name", SqliteType.Text, recurringJobName);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(
                command,
                r => new RecurringOccurrenceRun
                {
                    Occurrence = Occurrence(
                        r.GetInt64(0),
                        recurringJobName,
                        (RecurringOccurrenceState)r.GetInt32(1),
                        ReadTime(r, 2),
                        r.IsDBNull(3) ? null : ToJobId(r.GetInt64(3)),
                        r.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)r.GetInt32(4)),
                    JobState = r.IsDBNull(5) ? null : (JobState)r.GetInt32(5),
                    AttemptStartedAt = ReadOptionalTime(r, 6),
                    AttemptEndedAt = ReadOptionalTime(r, 7),
                },
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction: the expired jobs, those that finished longest ago first, are removed with their history,
    /// log lines and index entries, and their awaiting continuations cancelled.
    /// </remarks>
    public Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            IReadOnlyList<long> expired;
            await using (var command = scope.Command(_sql.GetExpiredJobs))
            {
                AddRetentions(command.Parameters, scope.Now, succeededRetention, cancelledRetention, deadLetteredRetention);
                Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
                expired = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            if (expired.Count == 0)
            {
                return JobRemoval.None;
            }

            var ids = expired.ToArray();
            var removed = await RemoveJobsAsync(scope, ids, ct).ConfigureAwait(false);
            var cancelled = await CancelOrphansAsync(scope, ids, [], node, ct).ConfigureAwait(false);
            return new JobRemoval(removed, ToResolved(cancelled.Select(static o => o.Job)));
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetLastOutcome, connection);
            Add(command.Parameters, "name", SqliteType.Text, recurringJobName);
            return await ReadFirstAsync(command, ReadOutcome, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, a probe of the outcomes' primary key per name.</remarks>
    public async Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct)
    {
        var names = StorePages.ValidateRecurringJobNames(recurringJobNames, nameof(recurringJobNames));
        ct.ThrowIfCancellationRequested();
        if (names.Count == 0)
        {
            return new Dictionary<string, RecurringJobOutcome>(StringComparer.Ordinal);
        }

        var outcomes = await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetLastOutcomes, connection);
            Add(command.Parameters, "names", SqliteType.Text, SqliteJson.Strings(names));
            return await ReadAllAsync(command, static r => (Name: r.GetString(6), Outcome: ReadOutcome(r)), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return outcomes.ToDictionary(static o => o.Name, static o => o.Outcome, StringComparer.Ordinal);
    }

    private static RecurringJobOutcome ReadOutcome(SqliteDataReader r) => new()
    {
        Kind = (RecurringJobOutcomeKind)r.GetInt32(0),
        OccurrenceId = r.GetInt64(1),
        ScheduledFor = ReadTime(r, 2),
        JobId = r.IsDBNull(3) ? null : ToJobId(r.GetInt64(3)),
        SkipReason = r.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)r.GetInt32(4),
        At = ReadTime(r, 5),
    };

    /// <inheritdoc/>
    /// <remarks>One indexed range read of the active recurring jobs' NextRunAt, decided by the store's clock.</remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        var now = Now();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetDueRecurringJobs, connection);
            AddTime(command.Parameters, "now", now);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction. Its first statement is the compare-and-set on the version read and on the store's time
    /// being earlier than <see cref="RecurringJobWrite.LandsBefore"/>, and for a trigger on maintenance being off and the
    /// NextRunAt read having come; a write that loses ends with nothing changed. The skips of a write that stops the
    /// job, the trigger's occurrences and the miss record follow in the same transaction.
    /// </remarks>
    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        JobTransition.RequireNode(node, nameof(node));
        var replacement = write.Replacement;
        if (replacement is not null)
        {
            RecurringJobRecord.Validate(replacement, nameof(write));
        }

        ct.ThrowIfCancellationRequested();
        var read = write.Read;
        return WriteAsync<RecurringJobWriteResult?>(async scope =>
        {
            RecurringJobRecord? written = null;
            await using (var command = scope.Command(replacement is null ? _sql.RemoveRecurringJob : _sql.ReplaceRecurringJob))
            {
                if (replacement is null)
                {
                    Add(command.Parameters, "name", SqliteType.Text, read.Name);
                }
                else
                {
                    AddRecurringJob(command.Parameters, replacement);
                    Add(command.Parameters, "version", SqliteType.Integer,
                        await NextCounterAsync(scope, SqliteStoreSql.RecurringVersionsCounter, 1, ct).ConfigureAwait(false));
                    AddFlag(command.Parameters, "is_trigger", write.IsTrigger);
                    AddTime(command.Parameters, "read_next_run_at", read.NextRunAt);
                }

                Add(command.Parameters, "read_version", SqliteType.Integer, read.Version);
                AddTime(command.Parameters, "lands_before", write.LandsBefore);
                if (replacement is null)
                {
                    if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                    {
                        return null;
                    }
                }
                else if (await ReadFirstValueAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false) is { } version)
                {
                    written = replacement with { NextRunAt = replacement.NextRunAt?.ToUniversalTime(), Version = version };
                }
                else
                {
                    return null;
                }
            }

            if (StopReason(read, replacement) is { } reason)
            {
                await SkipWaitingAsync(scope, read.Name, reason, int.MaxValue, ct).ConfigureAwait(false);
            }

            var decisions = new List<OccurrenceDecision>(write.Occurrences.Count);
            foreach (var occurrence in write.Occurrences)
            {
                decisions.Add(await DecideAsync(scope, occurrence, node, ct).ConfigureAwait(false));
            }

            var miss = write.Missed is { } missed
                ? await RecordMissAsync(scope, read.Name, missed, decisions, ct).ConfigureAwait(false)
                : null;
            return new RecurringJobWriteResult(written, decisions, miss);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetMisses, connection);
            Add(command.Parameters, "after", SqliteType.Integer, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadMiss, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>This store removes the oldest records first.</remarks>
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.RemoveExpiredMisses);
            Add(command.Parameters, "recorded_before", SqliteType.Integer, scope.Now.UtcTicks - retention.Ticks);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// As <see cref="ClaimJobAsync"/>, a plain read first: a job that is not enqueued is answered
    /// <see cref="JobClaimByIdOutcome.NotEnqueued"/> without the write lock. In the write transaction the job is judged as
    /// a claim judges a candidate, and claimed only when no refusal holds.
    /// </remarks>
    public async Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return new JobClaimById(JobClaimByIdOutcome.NotEnqueued);
        }

        RequireLeaseFits(Now(), leaseDuration, nameof(leaseDuration));
        var enqueued = await ReadAsync(async connection =>
        {
            await using var probe = Command(_sql.IsEnqueued, connection);
            Add(probe.Parameters, "id", SqliteType.Integer, id);
            return await ReadSingleAsync(probe, static r => r.GetBoolean(0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        if (!enqueued)
        {
            return new JobClaimById(JobClaimByIdOutcome.NotEnqueued);
        }

        return await WriteAsync(async scope =>
        {
            RequireLeaseFits(scope.Now, leaseDuration, nameof(leaseDuration));
            JobClaimByIdOutcome outcome;
            await using (var judge = scope.Command(_sql.JudgeClaimById))
            {
                Add(judge.Parameters, "id", SqliteType.Integer, id);
                outcome = await ReadSingleAsync(judge, static r => (JobClaimByIdOutcome)r.GetInt32(0), ct).ConfigureAwait(false);
            }

            if (outcome != JobClaimByIdOutcome.Claimed)
            {
                return new JobClaimById(outcome);
            }

            return await TakeAsync(scope, id, node, leaseDuration, ct).ConfigureAwait(false) is { } claimed
                ? new JobClaimById(claimed)
                : new JobClaimById(JobClaimByIdOutcome.NotEnqueued);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var depths = await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetQueueDepths, connection);
            return await ReadAllAsync(command, static r => (Queue: r.GetString(0), Count: r.GetInt64(1)), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return depths.ToDictionary(static depth => depth.Queue, static depth => depth.Count, StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement. It walks the queues that hold an enqueued job of any namespace through the claim's index, one entry
    /// per queue, keeping the namespace's, so it reads past the queues only other namespaces use between the page's
    /// queues; each listed queue's depth counts its enqueued jobs of the namespace. Names are compared by Unicode code
    /// point, as SQLite's BINARY collation orders their UTF-8 bytes.
    /// </remarks>
    public async Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateQueuePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetQueuePage, connection);
            Add(command.Parameters, "after", SqliteType.Text, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(
                command,
                static r => new QueueSummary
                {
                    Name = r.GetString(0),
                    Depth = r.GetInt64(1),
                    IsPaused = r.GetBoolean(2),
                    ConcurrencyLimit = r.IsDBNull(3) ? null : r.GetInt32(3),
                },
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>This store pushes no notifications, so the wait ends only when <paramref name="ct"/> is cancelled.</remarks>
    public Task WaitForWorkAsync(CancellationToken ct) => _noNotification.WaitAsync(ct);

    /// <inheritdoc/>
    /// <remarks>Read in one deferred transaction, so the counts are one snapshot.</remarks>
    public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();
        var now = Now();
        return ReadSnapshotAsync(async (connection, transaction) =>
        {
            (long Succeeded, long FailedAttempts) recent;
            await using (var command = Command(_sql.GetRecentCounts, connection, transaction))
            {
                AddTime(command.Parameters, "now", now);
                AddTime(command.Parameters, "from", TimeBefore(now, window));
                recent = await ReadSingleAsync(command, static r => (r.GetInt64(0), r.GetInt64(1)), ct).ConfigureAwait(false);
            }

            var byState = Enum.GetValues<JobState>().ToDictionary(static state => state, static _ => 0L);
            await using (var command = Command(_sql.GetStateCounts, connection, transaction))
            {
                foreach (var (state, count) in await ReadAllAsync(command, static r => ((JobState)r.GetInt32(0), r.GetInt64(1)), ct).ConfigureAwait(false))
                {
                    byState[state] = count;
                }
            }

            return new JobCounts(now, window, byState, recent.Succeeded, recent.FailedAttempts);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();
        var byIndex = query.Tag is not null || query.CorrelationId is not null;
        long? afterId = !byIndex && page.After is { } after ? IdCursor.Below(after) : null;
        if (afterId == 0)
        {
            // No id's text sorts before the cursor.
            return [];
        }

        // Each name is a walk of its own, so a name given twice would list its jobs twice.
        var names = query.Names?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        return await ReadAsync(async connection =>
        {
            await using var command = Command(byIndex ? _sql.QueryJobsByIndex : _sql.QueryJobs(query, names.Length, afterId is not null), connection);
            var p = command.Parameters;
            if (!byIndex)
            {
                Add(p, "after_id", SqliteType.Integer, afterId);
                for (var i = 0; i < names.Length; i++)
                {
                    Add(p, string.Create(CultureInfo.InvariantCulture, $"name_{i}"), SqliteType.Text, names[i]);
                }
            }
            else
            {
                // A correlation id usually names one flow of jobs, fewer than share a tag, so its entries are the ones walked.
                var (index, value, alsoIndex, alsoValue) = query.CorrelationId is { } correlationId
                    ? (IJobIndex.CorrelationIdIndex, correlationId, IJobIndex.TagIndex, query.Tag)
                    : (IJobIndex.TagIndex, query.Tag!, IJobIndex.CorrelationIdIndex, null);
                Add(p, "index_name", SqliteType.Text, index);
                Add(p, "value", SqliteType.Text, value);
                Add(p, "also_index", SqliteType.Text, alsoIndex);
                Add(p, "also_value", SqliteType.Text, alsoValue);
                Add(p, "after", SqliteType.Text, page.After?.Value);
            }

            Add(p, "state", SqliteType.Integer, (int?)query.State);
            Add(p, "names", SqliteType.Text, query.Names is { } given ? SqliteJson.Strings(given) : null);
            Add(p, "queue", SqliteType.Text, query.Queue);
            Add(p, "parent_id", SqliteType.Text, query.ParentId?.Value);
            AddTime(p, "from", query.CreatedFrom);
            AddTime(p, "before", query.CreatedBefore);
            Add(p, "size", SqliteType.Integer, page.Size);
            return await ReadAllAsync(command, ReadSummary, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
        _alerts.TakeLeaseAsync(node, leaseDuration, ct);

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        _alerts.RenewLeaseAsync(leaseToken, leaseDuration, ct);

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) =>
        _alerts.ReleaseLeaseAsync(leaseToken, ct);

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) =>
        _alerts.GetLeaseAsync(ct);

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        _alerts.PublishRulesAsync(leaseToken, rules, ct);

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) =>
        _alerts.GetRulesAsync(ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        _alerts.CreateDeliveryAsync(leaseToken, delivery, ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
        _alerts.UpdateDeliveryAsync(leaseToken, update, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        _alerts.GetDeliveriesAsync(after, maxCount, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
        _alerts.GetDueDeliveriesAsync(maxCount, ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        _alerts.RequestTestAsync(rule, node, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        _alerts.GetLatestDeliveriesAsync(state, maxCount, ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
        _alerts.CreateRuleDeliveryAsync(leaseToken, firing, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
        _alerts.CreateDigestsAsync(leaseToken, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, after the lease check. Events are positioned by their ids, which SQLite's one writer commits
    /// in order, so an event is read once it is committed and never passed over. Failure rates are counted from the
    /// store's first evaluation of a failure rate on, in whole minutes, so a window's start may be up to a minute late,
    /// and a job removed after its attempts were counted still counts in the window. An occurrence's start whose
    /// occurrence is no longer stored fires nothing.
    /// </remarks>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        _alerts.EvaluateRuleAsync(leaseToken, evaluation, ct);

    /// <inheritdoc/>
    public Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.RecordNodeStopped);
            Add(command.Parameters, "node", SqliteType.Text, node);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One insert in a write transaction: the table's primary key over the name and its unique constraint over the hash
    /// turn a held name or hash away with no row inserted.
    /// </remarks>
    public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct)
    {
        NewApiKey.Validate(key, nameof(key));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.InsertApiKey);
            Add(command.Parameters, "name", SqliteType.Text, key.Name);
            Add(command.Parameters, "scope", SqliteType.Integer, (int)key.Scope);
            Add(command.Parameters, "key_hash", SqliteType.Text, key.KeyHash);
            Add(command.Parameters, "created_by", SqliteType.Text, key.CreatedBy);
            Add(command.Parameters, "dashboard", SqliteType.Text, key.Dashboard);
            AddTime(command.Parameters, "created_at", key.CreatedAt);
            AddTime(command.Parameters, "expires_at", key.ExpiresAt);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        NewApiKey.RequireKeyHash(keyHash, nameof(keyHash));
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.FindApiKey, connection);
            Add(command.Parameters, "key_hash", SqliteType.Text, keyHash);
            return await ReadFirstAsync(command, ReadApiKey, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.FindApiKeyByName, connection);
            Add(command.Parameters, "name", SqliteType.Text, name);
            return await ReadFirstAsync(command, ReadApiKey, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetApiKeys, connection);
            return await ReadAllAsync(command, ReadApiKey, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement through the primary key.</remarks>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateApiKeyPage(dashboard, after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetApiKeyPage, connection);
            Add(command.Parameters, "dashboard", SqliteType.Text, dashboard);
            Add(command.Parameters, "after", SqliteType.Text, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadApiKey, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction: an update of the key only while it is active, then, when it changed no row, a read of
    /// whether the key exists, which no other write can change in between.
    /// </remarks>
    public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using (var revoke = scope.Command(_sql.RevokeApiKey))
            {
                Add(revoke.Parameters, "name", SqliteType.Text, name);
                if (await revoke.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
                {
                    return ApiKeyRevocationOutcome.Revoked;
                }
            }

            await using var exists = scope.Command(_sql.ApiKeyExists);
            Add(exists.Parameters, "name", SqliteType.Text, name);
            return await ReadSingleAsync(exists, static r => r.GetBoolean(0), ct).ConfigureAwait(false)
                ? ApiKeyRevocationOutcome.NotActive
                : ApiKeyRevocationOutcome.NotFound;
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>One update in a write transaction.</remarks>
    public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            // The statement's own @now is the store's clock; the expiries are judged by the caller's.
            await using var command = scope.Command(_sql.ExpireApiKeys);
            AddTime(command.Parameters, "expire_until", now);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>One insert in a write transaction, which the table's primary key over the node and time turns away.</remarks>
    public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        NodeSample.Validate(sample, nameof(sample));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.InsertNodeSample);
            var p = command.Parameters;
            Add(p, "node", SqliteType.Text, sample.Node);
            AddTime(p, "taken_at", sample.TakenAt);
            Add(p, "cpu", SqliteType.Real, sample.Cpu);
            Add(p, "working_set", SqliteType.Integer, sample.WorkingSet);
            Add(p, "gc_heap", SqliteType.Integer, sample.GcHeap);
            Add(p, "thread_pool_queue", SqliteType.Integer, sample.ThreadPoolQueue);
            Add(p, "in_flight", SqliteType.Integer, sample.InFlight);
            Add(p, "concurrency", SqliteType.Integer, sample.Concurrency);
            Add(p, "worker_utilisation", SqliteType.Real, sample.WorkerUtilisation);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetNodeSamples, connection);
            AddTime(command.Parameters, "since", since);
            return await ReadAllAsync(command, ReadNodeSample, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, a range of the samples' primary key per node.</remarks>
    public async Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        var named = StorePages.ValidateNodes(nodes, nameof(nodes));
        ct.ThrowIfCancellationRequested();
        if (named.Count == 0)
        {
            return [];
        }

        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetSamplesOfNodes, connection);
            AddTime(command.Parameters, "since", since);
            Add(command.Parameters, "nodes", SqliteType.Text, SqliteJson.Strings(named));
            return await ReadAllAsync(command, ReadNodeSample, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One delete in a write transaction, which no other write can interleave with.</remarks>
    public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.RemoveNodeSamples);
            AddTime(command.Parameters, "before", before);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, which SQLite's single writer serializes with every other record: the insert, whose id is
    /// never reused, then the removal of the namespace's launches past the newest <paramref name="keep"/>.
    /// </remarks>
    public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        NewLaunch.Validate(launch, nameof(launch));
        long? jobId = null;
        if (launch.JobId is { } given)
        {
            jobId = TryParseId(given, out var parsed) ? parsed : throw NewLaunch.ForeignJobId(nameof(launch));
        }

        NewLaunch.RequireKeep(keep, nameof(keep));
        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            long id;
            await using (var insert = scope.Command(_sql.InsertLaunch))
            {
                var p = insert.Parameters;
                Add(p, "kind", SqliteType.Integer, (int)launch.Kind);
                Add(p, "job_name", SqliteType.Text, launch.JobName);
                Add(p, "job_id", SqliteType.Integer, jobId);
                Add(p, "recurring_job_name", SqliteType.Text, launch.RecurringJobName);
                Add(p, "launched_by", SqliteType.Text, launch.LaunchedBy);
                AddTime(p, "launched_at", launch.LaunchedAt);
                id = await ReadSingleAsync(insert, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            await using var prune = scope.Command(_sql.PruneLaunches);
            Add(prune.Parameters, "keep", SqliteType.Integer, keep);
            await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return id;
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetLaunches, connection);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            return await ReadAllAsync(command, ReadLaunch, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement. Tags are in the order of their UTF-8 bytes (SQLite's BINARY collation), and a page's cursor is its
    /// last tag. A page reads each of its tags' entries and probes each entry's job, so its cost follows its tags'
    /// entries, however many jobs the store holds.
    /// </remarks>
    public async Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();
        var rows = await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetTagSummaries, connection);
            Add(command.Parameters, "after", SqliteType.Text, page.After);
            Add(command.Parameters, "size", SqliteType.Integer, page.Size);
            return await ReadAllAsync(
                command,
                static r => new TagSummary
                {
                    Tag = r.GetString(0),
                    Jobs = r.GetInt64(1),
                    Succeeded = r.GetInt64(2),
                    DeadLettered = r.GetInt64(3),
                },
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // The statement adds the tag after the page, uncounted, when one follows.
        var tags = rows.Count > page.Size ? rows.Take(page.Size).ToArray() : rows;
        return new TagSummaryList { Tags = tags, Next = rows.Count > page.Size ? tags[^1].Tag : null };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Two statements in one read transaction, so both see one snapshot: every key, which the settings and the processing
    /// jobs bound, then the states of the page's keys. The keys are ordered and paged here: SQLite's BINARY order is by
    /// UTF-8 bytes, which puts a supplementary character before U+E000 to U+FFFF, and ordinal order after them. Waiting
    /// jobs are counted among every enqueued job of the namespace.
    /// </remarks>
    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        ThrottleKeyState.ValidateRead(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return ReadSnapshotAsync<IReadOnlyList<ThrottleKeyState>>(async (connection, transaction) =>
        {
            string[] keys;
            await using (var command = Command(_sql.GetThrottleKeyNames, connection, transaction))
            {
                var all = await ReadAllAsync(command, static r => r.GetString(0), ct).ConfigureAwait(false);
                keys = [.. all.Where(key => after is null || string.CompareOrdinal(key, after) > 0).Order(StringComparer.Ordinal).Take(maxCount)];
            }

            if (keys.Length == 0)
            {
                return [];
            }

            await using var states = Command(_sql.GetThrottleKeys, connection, transaction);
            Add(states.Parameters, "keys", SqliteType.Text, SqliteJson.Strings(keys));
            return await ReadAllAsync(
                states,
                static r => new ThrottleKeyState
                {
                    Key = r.GetString(0),
                    ConcurrencyKeyMax = r.IsDBNull(1) ? null : r.GetInt32(1),
                    RateLimit = ReadRateLimit(r, 2),
                    Running = r.GetInt64(5),
                    Holders = Array.ConvertAll(SqliteJson.ReadRequiredNumbers(r.GetString(6)), ToJobId),
                    Waiting = r.GetInt64(7),
                    WaitingSince = ReadOptionalTime(r, 8),
                },
                ct).ConfigureAwait(false);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction: the parent's state is read, the continuation's state decided from it, and its unique key
    /// by the unique index, as <see cref="CreateJobAsync"/> decides it; no finish of the parent can come between.
    /// </remarks>
    public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ContinuationRules.RequireJobCondition(condition, nameof(condition));
        if (job.ParentId is not { } parentId)
        {
            throw new ArgumentException("A continuation needs the parent id of the job it continues.", nameof(job));
        }

        ContinuationRules.RequireNoTime(job, nameof(job));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(parentId, out var parent))
        {
            return Task.FromResult<JobCreation?>(null);
        }

        return WriteAsync<JobCreation?>(async scope =>
        {
            if (await GetJobAsync(scope, parent, ct).ConfigureAwait(false) is not { } parentJob)
            {
                return null;
            }

            var (state, reason) = ContinuationRules.Resolve(parentJob.State, condition) ?? (JobState.Awaiting, JobTransitionReason.Created);
            var stored = await CreateStoredJobAsync(scope, job, state, reason, condition, parentId.Value, continues: parent, batchId: null, node, ct)
                .ConfigureAwait(false);
            return stored.IsCreated
                ? new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created, state)
                : new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate);
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, so no claimer sees the first step before the commit. A step that continues the holder of
    /// a duplicate key takes its state from the holder's. A step refused under <see cref="DuplicatePolicy.Error"/> rolls
    /// the whole chain back.
    /// </remarks>
    public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(steps);
        JobTransition.RequireNode(node, nameof(node));
        if (steps.Count == 0)
        {
            throw new ArgumentException("A chain has at least one step.", nameof(steps));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i] ?? throw new ArgumentNullException(nameof(steps), $"Step {i} of the chain is null.");
            ContinuationRules.RequireNoTime(step, nameof(steps));
            if (i > 0 && step.ParentId is not null)
            {
                throw new ArgumentException(
                    $"Step {i} of the chain has a parent id; every step after the first continues the step before it.", nameof(steps));
            }
        }

        ct.ThrowIfCancellationRequested();
        return WriteAsync<IReadOnlyList<JobCreation>>(async scope =>
        {
            var creations = new List<JobCreation>(steps.Count);
            (long Id, JobState State)? previous = null;
            foreach (var step in steps)
            {
                var (state, reason) = previous is { } before
                    ? ContinuationRules.Resolve(before.State, ContinuationCondition.OnSuccess) ?? (JobState.Awaiting, JobTransitionReason.Created)
                    : (JobState.Enqueued, JobTransitionReason.Created);
                var stored = await CreateStoredJobAsync(
                    scope,
                    step,
                    state,
                    reason,
                    previous is null ? null : ContinuationCondition.OnSuccess,
                    previous is { } parent ? ToJobId(parent.Id).Value : step.ParentId?.Value,
                    continues: previous?.Id,
                    batchId: null,
                    node,
                    ct).ConfigureAwait(false);
                if (stored.IsCreated)
                {
                    creations.Add(new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created, state));
                    previous = (stored.Id, state);
                    continue;
                }

                creations.Add(new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate));
                if (step.DuplicatePolicy == DuplicatePolicy.Error)
                {
                    scope.Discard();
                    return creations;
                }

                // The next step continues the holder, an active job, in the state the holder is in.
                previous = (stored.Id, stored.HolderState!.Value);
            }

            return creations;
        }, ct);
    }

    /// <inheritdoc/>
    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct)
    {
        RequireThrottleKey(key);
        if (max is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(max));
        }

        ct.ThrowIfCancellationRequested();
        return ChangeThrottleAsync(key, current => current with { ConcurrencyKeyMax = max }, ct);
    }

    /// <inheritdoc/>
    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct)
    {
        RequireThrottleKey(key);
        ct.ThrowIfCancellationRequested();
        return ChangeThrottleAsync(key, current => current with { RateLimit = limit }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetThrottles, connection);
            return await ReadAllAsync(
                command,
                static r => new ThrottleSettings
                {
                    Key = r.GetString(0),
                    ConcurrencyKeyMax = r.IsDBNull(1) ? null : r.GetInt32(1),
                    RateLimit = ReadRateLimit(r, 2),
                },
                ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // SQLite's BINARY order is by UTF-8 bytes, which puts a surrogate pair before U+E000 to U+FFFF; ordinal order
        // is by UTF-16 code units.
        return [.. settings.OrderBy(static s => s.Key, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction, so no claimer sees a member before the commit. The batch row is written first, then each
    /// member as a chain step is stored, then the continuations with the batch's member count and state. A job under
    /// <see cref="DuplicatePolicy.Error"/> whose key is held rolls the whole batch back.
    /// </remarks>
    public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        JobTransition.RequireNode(node, nameof(node));
        if (batch.Members.Count == 0)
        {
            throw new ArgumentException("A batch has at least one member.", nameof(batch));
        }

        foreach (var member in batch.Members)
        {
            ContinuationRules.RequireNoTime(member, nameof(batch));
        }

        foreach (var continuation in batch.Continuations)
        {
            ContinuationRules.RequireBatchCondition(continuation.Condition, nameof(batch));
            ContinuationRules.RequireNoTime(continuation.Job, nameof(batch));
            if (continuation.Job.ParentId is not null)
            {
                throw new ArgumentException("A batch continuation continues its batch, not a job, so it has no parent id.", nameof(batch));
            }
        }

        ct.ThrowIfCancellationRequested();
        return WriteAsync(async scope =>
        {
            long batchId;
            await using (var insert = scope.Command(_sql.InsertBatch))
            {
                Add(insert.Parameters, "name", SqliteType.Text, batch.Name);
                batchId = await ReadSingleAsync(insert, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            var members = new List<JobCreation>(batch.Members.Count);
            foreach (var member in batch.Members)
            {
                // A batch's jobs continue no job: a member keeps the correlation id its client gave, as a batch continuation does.
                var stored = await CreateStoredJobAsync(
                    scope, member, JobState.Enqueued, JobTransitionReason.Created, condition: null, member.ParentId?.Value, continues: null, batchId, node, ct)
                    .ConfigureAwait(false);
                members.Add(stored.IsCreated
                    ? new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created, JobState.Enqueued)
                    : new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate));
                if (!stored.IsCreated && member.DuplicatePolicy == DuplicatePolicy.Error)
                {
                    scope.Discard();
                    return new BatchCreation(null, null, members, []);
                }
            }

            var memberCount = members.Count(static c => c.Outcome == JobCreationOutcome.Created);
            var state = BatchRules.StateAtCreation(memberCount);
            await using (var finish = scope.Command(_sql.SetBatchMembers))
            {
                Add(finish.Parameters, "id", SqliteType.Integer, batchId);
                Add(finish.Parameters, "state", SqliteType.Integer, (int)state);
                Add(finish.Parameters, "member_count", SqliteType.Integer, memberCount);
                await finish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var continuations = new List<JobCreation>(batch.Continuations.Count);
            foreach (var continuation in batch.Continuations)
            {
                var (continuationState, reason) = BatchRules.Release(state, continuation.Condition) is { } released
                    ? (JobState.Enqueued, released)
                    : (JobState.Awaiting, JobTransitionReason.Created);
                var stored = await CreateStoredJobAsync(
                    scope, continuation.Job, continuationState, reason, continuation.Condition, parentId: null, continues: null, batchId, node, ct)
                    .ConfigureAwait(false);
                continuations.Add(stored.IsCreated
                    ? new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created, continuationState)
                    : new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate));
                if (!stored.IsCreated && continuation.Job.DuplicatePolicy == DuplicatePolicy.Error)
                {
                    scope.Discard();
                    return new BatchCreation(null, null, members, continuations);
                }
            }

            return new BatchCreation(ToBatchId(batchId), state, members, continuations);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batchId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseBatchId(batchId, out var id))
        {
            return null;
        }

        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetBatch, connection);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            return await ReadFirstAsync(command, static r => ReadBatch(r, 0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction: the batches that qualify are picked, lowest id first, as many as fit, and each is removed
    /// with its stored members, their history, log lines and index entries; the awaiting continuations of both are
    /// cancelled, as <see cref="DeleteJobAsync"/> cancels them.
    /// </remarks>
    public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return WriteAsync<IReadOnlyList<BatchRemoval>>(async scope =>
        {
            IReadOnlyList<long> taken;
            await using (var command = scope.Command(_sql.GetRemovableBatches))
            {
                AddRetentions(command.Parameters, scope.Now, succeededRetention, cancelledRetention, deadLetteredRetention);
                Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
                taken = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            if (taken.Count == 0)
            {
                return [];
            }

            var removals = new List<(BatchInfo Batch, List<JobInfo> Members, List<JobInfo> Continuations)>(taken.Count);
            var batchOfMember = new Dictionary<long, int>();
            foreach (var batchId in taken)
            {
                List<JobInfo> members;
                await using (var command = scope.Command(_sql.RemoveMembers))
                {
                    Add(command.Parameters, "id", SqliteType.Integer, batchId);
                    members = [.. (await ReadAllAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false)).OrderBy(static j => ToId(j.Id))];
                }

                BatchInfo removed;
                await using (var command = scope.Command(_sql.RemoveBatch))
                {
                    Add(command.Parameters, "id", SqliteType.Integer, batchId);
                    removed = await ReadSingleAsync(command, static r => ReadBatch(r, 0), ct).ConfigureAwait(false);
                }

                foreach (var member in members)
                {
                    batchOfMember.Add(ToId(member.Id), removals.Count);
                }

                removals.Add((removed, members, []));
            }

            var memberIds = batchOfMember.Keys.ToArray();
            if (memberIds.Length > 0)
            {
                await using var unindex = scope.Command(_sql.UnindexJobs);
                Add(unindex.Parameters, "ids", SqliteType.Text, SqliteJson.Numbers(memberIds));
                await unindex.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var byBatch = taken.Select(static (id, index) => (id, index)).ToDictionary(static b => b.id, static b => b.index);
            foreach (var (job, rootJob, rootBatch) in await CancelOrphansAsync(scope, memberIds, [.. taken], node, ct).ConfigureAwait(false))
            {
                var index = rootBatch is { } batch ? byBatch[batch] : batchOfMember[rootJob!.Value];
                removals[index].Continuations.Add(job);
            }

            return removals.ConvertAll(static r => new BatchRemoval(r.Batch, r.Members, ToResolved(r.Continuations)));
        }, ct);
    }

    /// <inheritdoc/>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();
        return ChangeIndexAsync(_sql.AddIndexEntry, jobId, index, value, ct);
    }

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();
        return ChangeIndexAsync(_sql.RemoveIndexEntry, jobId, index, value, ct);
    }

    /// <inheritdoc/>
    /// <remarks>Ids are ordered by their UTF-8 bytes, SQLite's BINARY collation, which for ids is their ordinal order.</remarks>
    public async Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.QueryIndex, connection);
            Add(command.Parameters, "index_name", SqliteType.Text, index);
            Add(command.Parameters, "value", SqliteType.Text, value);
            Add(command.Parameters, "after", SqliteType.Text, page.After?.Value);
            Add(command.Parameters, "size", SqliteType.Integer, page.Size);
            return await ReadAllAsync(command, static r => new JobId(r.GetString(0)), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<long> CountAsync(string index, string value, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.CountIndex, connection);
            Add(command.Parameters, "index_name", SqliteType.Text, index);
            Add(command.Parameters, "value", SqliteType.Text, value);
            return await ReadSingleAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction reads the job's tags while the attempt holds it, then appends the tag and files its index
    /// entry, so adds to one job take turns and none passes the limit. Another namespace's job is not held by the
    /// attempt, as an id never created.
    /// </remarks>
    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentNullException.ThrowIfNull(tag);
        if (JobTags.FindProblem(tag) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid. {problem}", nameof(tag));
        }

        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult(false);
        }

        return WriteAsync(async scope =>
        {
            string? tags;
            await using (var read = scope.Command(_sql.GetHeldTags))
            {
                Add(read.Parameters, "id", SqliteType.Integer, id);
                Add(read.Parameters, "lease_token", SqliteType.Text, leaseToken);
                tags = await ReadFirstAsync(read, static r => r.GetString(0), ct).ConfigureAwait(false);
            }

            if (tags is null)
            {
                return false;
            }

            var carried = SqliteJson.ReadStrings(tags);
            if (carried.Contains(tag, StringComparer.Ordinal))
            {
                return true;
            }

            if (carried.Length >= NewJob.MaxTagCount)
            {
                throw new ArgumentException(
                    $"Job {jobId} already carries {NewJob.MaxTagCount} tags, the most a job carries, so the tag was not added.", nameof(tag));
            }

            await using var add = scope.Command(_sql.AddJobTag);
            Add(add.Parameters, "id", SqliteType.Integer, id);
            Add(add.Parameters, "tag", SqliteType.Text, tag);
            await add.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One write transaction reads the log's size and mark while the run holds the job, stores the lines that fit, and
    /// writes the new size and mark, so appends to one job take turns. The sizes are the lines' own
    /// <see cref="JobLogLine.Size"/>. Another namespace's job is not held by the run, as an id never created.
    /// </remarks>
    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobLogAppend.Validate(append, nameof(append));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult(JobLogAppendOutcome.NotHeld);
        }

        return WriteAsync(async scope =>
        {
            (long Size, bool Truncated, int LastLine)? log;
            await using (var read = scope.Command(_sql.GetHeldLog))
            {
                Add(read.Parameters, "id", SqliteType.Integer, id);
                Add(read.Parameters, "lease_token", SqliteType.Text, leaseToken);
                log = await ReadFirstValueAsync(read, static r => (r.GetInt64(0), r.GetBoolean(1), r.GetInt32(2)), ct).ConfigureAwait(false);
            }

            if (log is not { } held)
            {
                return JobLogAppendOutcome.NotHeld;
            }

            // Sizes are positive, so the lines whose running size fits are a prefix of the given ones.
            var size = held.Size;
            var kept = 0;
            if (!held.Truncated)
            {
                foreach (var line in append.Lines)
                {
                    if (size + line.Size > append.Limit)
                    {
                        break;
                    }

                    size += line.Size;
                    kept++;
                }
            }

            for (var i = 0; i < kept; i++)
            {
                var line = append.Lines[i];
                await using var insert = scope.Command(_sql.InsertLogLine);
                var p = insert.Parameters;
                Add(p, "id", SqliteType.Integer, id);
                Add(p, "line_no", SqliteType.Integer, held.LastLine + i + 1);
                Add(p, "attempt", SqliteType.Integer, line.Attempt);
                AddTime(p, "logged_at", line.At);
                Add(p, "level", SqliteType.Integer, (int)line.Level);
                Add(p, "category", SqliteType.Text, line.Category);
                Add(p, "message", SqliteType.Text, line.Message);
                Add(p, "property_keys", SqliteType.Text, SqliteJson.Strings(line.Properties.Select(static e => (string?)e.Key)));
                Add(p, "property_values", SqliteType.Text, SqliteJson.Strings(line.Properties.Select(static e => e.Value)));
                Add(p, "exception", SqliteType.Text, line.Exception);
                Add(p, "size", SqliteType.Integer, line.Size);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var truncated = held.Truncated || append.Truncated || kept < append.Lines.Count;
            await using (var write = scope.Command(_sql.SetLogSize))
            {
                Add(write.Parameters, "id", SqliteType.Integer, id);
                Add(write.Parameters, "log_size", SqliteType.Integer, size);
                AddFlag(write.Parameters, "log_truncated", truncated);
                await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return truncated ? JobLogAppendOutcome.Truncated : JobLogAppendOutcome.Appended;
        }, ct);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, so the lines, the size and the mark are read as one snapshot.</remarks>
    public async Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        return await ReadAsync(async connection =>
        {
            await using var command = Command(_sql.GetJobLog, connection);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            var (truncated, size) = (reader.GetBoolean(0), reader.GetInt64(1));
            var lines = new List<JobLogLine>();
            do
            {
                if (!reader.IsDBNull(2))
                {
                    lines.Add(ReadLogLine(reader));
                }
            }
            while (await reader.ReadAsync(ct).ConfigureAwait(false));

            return new JobLog { Lines = lines, Truncated = truncated, Size = size };
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, which checks the lease and writes the progress with the store's time.</remarks>
    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobProgress.Validate(fraction, message);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return Task.FromResult(false);
        }

        return WriteAsync(async scope =>
        {
            await using var command = scope.Command(_sql.SetJobProgress);
            Add(command.Parameters, "id", SqliteType.Integer, id);
            Add(command.Parameters, "lease_token", SqliteType.Text, leaseToken);
            Add(command.Parameters, "fraction", SqliteType.Real, fraction);
            Add(command.Parameters, "message", SqliteType.Text, message);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, ct);
    }

    /// <summary>
    /// Releases the store's pooled connections, and with them the file, for it and every store <see cref="ForNamespace"/>
    /// gave. Every call after the first does nothing, and so does every call on a store <see cref="ForNamespace"/> gave.
    /// A call that would open a connection afterwards throws <see cref="ObjectDisposedException"/>; one already running
    /// ends as it would have, and its connection is closed when it is returned.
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
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);

        // The write gate is left undisposed: a write in flight releases it when it ends, and a disposed gate would throw
        // from that release, hiding the write's own outcome. It holds no OS handle: its wait handle is never asked for.
    }

    /// <exception cref="ObjectDisposedException">The store that owns the pool was disposed.</exception>
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _owner._disposed) != 0, this);

    /// <summary>The store's time: its clock read once, with a zero offset.</summary>
    internal DateTimeOffset Now() => _timeProvider.GetUtcNow().ToUniversalTime();

    /// <summary>Opens a connection from the store's pool, with foreign keys on.</summary>
    /// <exception cref="ObjectDisposedException">The store was disposed: a connection opened now would refill the pool.</exception>
    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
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
    /// returns, unless it discarded the scope; rolls back when it throws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The write lock is the correctness: what <paramref name="write"/> reads cannot change before it commits.
    /// </para>
    /// <para>
    /// While another connection holds the lock, such as an application's transaction that a transactional enqueue wrote
    /// to and has not yet committed or rolled back, the write waits for it in one-second attempts, ending early when
    /// <paramref name="ct"/> is cancelled, for up to the connection string's Default Timeout (30 seconds unless set; 0
    /// waits until cancelled), then fails with SQLite's busy error. It holds the gate meanwhile, so the node's other
    /// writes wait behind it.
    /// </para>
    /// </remarks>
    internal async Task<T> WriteAsync<T>(Func<Scope, Task<T>> write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = TakeWriteLock(
                connection, static c => c.BeginTransaction(deferred: false), WriteLockAttempts(connection), waiting: null, ct);
            var scope = new Scope(this, connection, transaction, Now());
            var result = await write(scope).ConfigureAwait(false);
            if (scope.Discarded)
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Runs a read of one statement, or of statements that need no common snapshot, on a pooled connection.</summary>
    internal async Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> read, CancellationToken ct)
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
    /// Runs <paramref name="take"/>, which needs SQLite's write lock (beginning a write transaction, or turning on
    /// write-ahead logging), in attempts of <see cref="WriteLockAttemptSeconds"/> each while another connection holds the
    /// lock, checking <paramref name="ct"/> between them: Microsoft.Data.Sqlite's own wait for the lock is a synchronous
    /// loop that ignores it.
    /// </summary>
    /// <param name="connection">The connection that takes the lock.</param>
    /// <param name="take">The statement that takes the lock, run on <paramref name="connection"/>.</param>
    /// <param name="attempts">How many attempts are made before SQLite's busy error is thrown; 0 for no limit.</param>
    /// <param name="waiting">Called after each attempt that found the lock held.</param>
    /// <param name="ct">Ends the wait between two attempts.</param>
    private static T TakeWriteLock<T>(
        SqliteConnection connection, Func<SqliteConnection, T> take, int attempts, Action? waiting, CancellationToken ct)
    {
        // Commands take the connection's timeout as their own; the caller's statements keep the configured one.
        var timeout = connection.DefaultTimeout;
        connection.DefaultTimeout = WriteLockAttemptSeconds;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return take(connection);
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode == SqliteBusy && (attempts == 0 || attempt < attempts))
                {
                    waiting?.Invoke();
                }
            }
        }
        finally
        {
            connection.DefaultTimeout = timeout;
        }
    }

    /// <summary>
    /// How many attempts an ordinary write makes at the write lock: as many as fit in the connection string's Default
    /// Timeout, the busy wait its owner configured; 0, no limit, when that is 0.
    /// </summary>
    private static int WriteLockAttempts(SqliteConnection connection) =>
        connection.DefaultTimeout <= 0 ? 0 : (connection.DefaultTimeout + WriteLockAttemptSeconds - 1) / WriteLockAttemptSeconds;

    private static int Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }

    /// <summary>Turns on write-ahead logging, and returns the journal mode SQLite reports in force after it.</summary>
    private static string? EnableWriteAheadLogging(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = SqliteStoreSql.WriteAheadLogging;
        return command.ExecuteScalar() as string;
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

    /// <summary>
    /// Issues the next <paramref name="count"/> values of a counter of <see cref="SqliteStoreSql"/>, inside the write's
    /// transaction; returns the last of them.
    /// </summary>
    internal async Task<long> NextCounterAsync(Scope scope, string counter, int count, CancellationToken ct)
    {
        await using var command = scope.Command(_sql.NextCounter);
        Add(command.Parameters, "counter", SqliteType.Text, counter);
        Add(command.Parameters, "count", SqliteType.Integer, count);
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
    internal SqliteCommand Command(string sql, SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        Add(command.Parameters, "namespace", SqliteType.Text, _namespace);
        return command;
    }

    /// <summary>Adds a parameter, named without its prefix (the statement writes <c>@name</c>); null is SQL NULL.</summary>
    internal static void Add(SqliteParameterCollection parameters, string name, SqliteType type, object? value) =>
        parameters.Add(new SqliteParameter(name, type) { Value = value ?? DBNull.Value });

    /// <summary>Adds a time as UTC ticks, the form every time column keeps.</summary>
    internal static void AddTime(SqliteParameterCollection parameters, string name, DateTimeOffset? time) =>
        Add(parameters, name, SqliteType.Integer, time?.UtcTicks);

    /// <summary>
    /// The time <paramref name="duration"/> before <paramref name="now"/>, or the earliest representable time when that
    /// is earlier: a window or an age reaching back past it starts at the earliest time.
    /// </summary>
    internal static DateTimeOffset TimeBefore(DateTimeOffset now, TimeSpan duration) =>
        new(now.UtcTicks - Math.Min(duration.Ticks, now.UtcTicks), TimeSpan.Zero);

    /// <summary>Adds a duration as ticks, the form every duration column keeps.</summary>
    internal static void AddDuration(SqliteParameterCollection parameters, string name, TimeSpan? duration) =>
        Add(parameters, name, SqliteType.Integer, duration?.Ticks);

    /// <summary>Adds a boolean as 0 or 1.</summary>
    internal static void AddFlag(SqliteParameterCollection parameters, string name, bool? value) =>
        Add(parameters, name, SqliteType.Integer, value is { } flag ? (flag ? 1L : 0L) : null);

    internal static async Task<T> ReadSingleAsync<T>(SqliteCommand command, Func<SqliteDataReader, T> read, CancellationToken ct)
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

    /// <summary>The first row's value, or null when the statement returns none.</summary>
    internal static async Task<T?> ReadFirstAsync<T>(SqliteCommand command, Func<SqliteDataReader, T?> read, CancellationToken ct)
        where T : class
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? read(reader) : null;
    }

    /// <summary>The first row's value, or null when the statement returns none.</summary>
    internal static async Task<T?> ReadFirstValueAsync<T>(SqliteCommand command, Func<SqliteDataReader, T> read, CancellationToken ct)
        where T : struct
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? read(reader) : null;
    }

    internal static async Task<IReadOnlyList<T>> ReadAllAsync<T>(SqliteCommand command, Func<SqliteDataReader, T> read, CancellationToken ct)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    internal static string? ReadText(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>Reads a time column: UTC ticks.</summary>
    internal static DateTimeOffset ReadTime(SqliteDataReader reader, int ordinal) => new(reader.GetInt64(ordinal), TimeSpan.Zero);

    private static DateTimeOffset? ReadOptionalTime(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ReadTime(reader, ordinal);

    /// <summary>Reads a duration column: ticks.</summary>
    private static TimeSpan ReadDuration(SqliteDataReader reader, int ordinal) => TimeSpan.FromTicks(reader.GetInt64(ordinal));

    /// <summary>Reads a key in the column order of <see cref="SqliteStoreSql.FindApiKey"/>.</summary>
    private static ApiKeyInfo ReadApiKey(SqliteDataReader reader) => new()
    {
        Name = reader.GetString(0),
        Scope = (ApiKeyScope)reader.GetInt32(1),
        KeyHash = reader.GetString(2),
        CreatedBy = reader.GetString(3),
        CreatedAt = ReadTime(reader, 4),
        ExpiresAt = ReadOptionalTime(reader, 5),
        State = (ApiKeyState)reader.GetInt32(6),
        Dashboard = reader.GetString(7),
    };

    /// <summary>Reads a node sample in the column order of <see cref="SqliteStoreSql.GetNodeSamples"/>.</summary>
    private static NodeRecord ReadNode(SqliteDataReader r)
    {
        var recurring = SqliteJson.ReadMap(r.GetString(2));
        return new NodeRecord
        {
            Node = r.GetString(0),
            Names = SqliteJson.ReadRequiredStrings(r.GetString(1)).ToFrozenSet(StringComparer.Ordinal),
            RecurringJobs = recurring.Count == 0 ? ReadOnlyDictionary<string, string>.Empty : recurring,
            LastHeartbeatAt = ReadTime(r, 3),
            Namespace = ReadText(r, 4),
            StoppedAt = ReadOptionalTime(r, 5),
        };
    }

    private static NodeSample ReadNodeSample(SqliteDataReader reader) => new()
    {
        Node = reader.GetString(0),
        TakenAt = ReadTime(reader, 1),
        Cpu = reader.GetDouble(2),
        WorkingSet = reader.GetInt64(3),
        GcHeap = reader.GetInt64(4),
        ThreadPoolQueue = reader.GetInt64(5),
        InFlight = reader.GetInt32(6),
        Concurrency = reader.IsDBNull(7) ? null : reader.GetInt32(7),
        WorkerUtilisation = reader.IsDBNull(8) ? null : reader.GetDouble(8),
    };

    /// <summary>Reads a launch in the column order of <see cref="SqliteStoreSql.GetLaunches"/>.</summary>
    private static LaunchInfo ReadLaunch(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Kind = (LaunchKind)reader.GetInt32(1),
        JobName = reader.GetString(2),
        JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
        RecurringJobName = ReadText(reader, 4),
        LaunchedBy = reader.GetString(5),
        LaunchedAt = ReadTime(reader, 6),
    };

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

    /// <summary>Whether the connection string opens the file read-only: by its Mode, or by a file: URI's mode.</summary>
    private static bool IsReadOnly(SqliteConnectionStringBuilder builder) =>
        builder.Mode == SqliteOpenMode.ReadOnly
        || (builder.DataSource.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && builder.DataSource.Contains("mode=ro", StringComparison.OrdinalIgnoreCase));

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

    /// <summary>
    /// Creates a job, as <see cref="CreateJobAsync"/> does, in the scope's transaction: the job stored, or the active job
    /// holding its key, with a scheduled holder's time moved under <see cref="DuplicatePolicy.ReplaceSchedule"/>.
    /// </summary>
    private async Task<JobCreation> CreateAsync(Scope scope, NewJob job, string node, CancellationToken ct)
    {
        var now = scope.Now;
        if (job.Delay is { } delay && (delay > DateTimeOffset.MaxValue - now || delay < DateTimeOffset.MinValue - now))
        {
            throw new ArgumentOutOfRangeException(nameof(job), job.Delay, "The store's time plus the delay is not a representable time.");
        }

        var due = job.ScheduledAt ?? (job.Delay is { } d ? now + d : null);
        var state = due > now ? JobState.Scheduled : JobState.Enqueued;
        var stored = await StoreJobAsync(
            scope, job, state, JobTransitionReason.Created, due, condition: null, job.ParentId?.Value, continues: null, batchId: null,
            occurrenceId: null, node, ct).ConfigureAwait(false);
        if (stored.IsCreated)
        {
            return new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created);
        }

        if (stored.HolderState == JobState.Scheduled && job.DuplicatePolicy == DuplicatePolicy.ReplaceSchedule && due is { } at)
        {
            await using var reschedule = scope.Command(_sql.Reschedule);
            Add(reschedule.Parameters, "id", SqliteType.Integer, stored.Id);
            AddTime(reschedule.Parameters, "scheduled_at", at);
            await reschedule.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Rescheduled);
        }

        return new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate);
    }

    /// <summary>
    /// Stores a continuation, a chain step or a batch's job, with no time, in <paramref name="state"/>; or, when an active
    /// job holds its unique key, stores nothing and returns that job. A job that continues another
    /// (<paramref name="continues"/>) takes that job's correlation id, and the one given only when that job has none.
    /// </summary>
    private Task<StoredJob> CreateStoredJobAsync(
        Scope scope,
        NewJob job,
        JobState state,
        JobTransitionReason reason,
        ContinuationCondition? condition,
        string? parentId,
        long? continues,
        long? batchId,
        string node,
        CancellationToken ct) =>
        StoreJobAsync(scope, job, state, reason, scheduledAt: null, condition, parentId, continues, batchId, occurrenceId: null, node, ct);

    /// <summary>
    /// Stores one job with its first transition and index entries, unless the unique index refuses its key; then reads
    /// the active job holding the key, which no other write can change before the scope commits.
    /// </summary>
    private async Task<StoredJob> StoreJobAsync(
        Scope scope,
        NewJob job,
        JobState state,
        JobTransitionReason reason,
        DateTimeOffset? scheduledAt,
        ContinuationCondition? condition,
        string? parentId,
        long? continues,
        long? batchId,
        long? occurrenceId,
        string node,
        CancellationToken ct)
    {
        long? id;
        await using (var insert = scope.Command(_sql.InsertJob))
        {
            var p = insert.Parameters;
            Add(p, "name", SqliteType.Text, job.Name);
            Add(p, "queue", SqliteType.Text, job.Queue);
            Add(p, "priority", SqliteType.Integer, job.Priority);
            Add(p, "state", SqliteType.Integer, (int)state);
            Add(p, "payload", SqliteType.Text, job.Payload);
            AddTime(p, "scheduled_at", scheduledAt);
            Add(p, "enqueue_order", SqliteType.Integer, state == JobState.Enqueued
                ? await NextCounterAsync(scope, SqliteStoreSql.EnqueueOrderCounter, 1, ct).ConfigureAwait(false)
                : null);
            Add(p, "max_attempts", SqliteType.Integer, job.MaxAttempts);
            Add(p, "retry_delay_ticks", SqliteType.Text, SqliteJson.Ticks(job.RetryDelays));
            AddDuration(p, "timeout_ticks", job.Timeout);
            Add(p, "parent_id", SqliteType.Text, parentId);
            Add(p, "trace_parent", SqliteType.Text, job.TraceParent);
            Add(p, "trace_state", SqliteType.Text, job.TraceState);
            Add(p, "unique_key", SqliteType.Text, job.UniqueKey);
            Add(p, "occurrence_id", SqliteType.Integer, occurrenceId);
            Add(p, "condition", SqliteType.Integer, (int?)condition);
            Add(p, "concurrency_key", SqliteType.Text, job.ConcurrencyKey);
            Add(p, "rate_limit_key", SqliteType.Text, job.RateLimitKey);
            AddFlag(p, "long_running", job.IsLongRunning);
            Add(p, "batch_id", SqliteType.Integer, batchId);
            Add(p, "tags", SqliteType.Text, SqliteJson.Strings(job.Tags));
            Add(p, "continues", SqliteType.Integer, continues);
            Add(p, "correlation_id", SqliteType.Text, job.CorrelationId);
            Add(p, "parameters", SqliteType.Text, SqliteJson.Map(job.Parameters));
            id = await ReadFirstValueAsync(insert, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        }

        if (id is { } created)
        {
            await RecordCreatedAsync(scope, [created], reason, node, ct).ConfigureAwait(false);
            return new StoredJob(created, IsCreated: true, HolderState: null);
        }

        await using var find = scope.Command(_sql.FindHolder);
        Add(find.Parameters, "unique_key", SqliteType.Text, job.UniqueKey);
        var holder = await ReadFirstValueAsync(find, static r => (Id: r.GetInt64(0), State: (JobState)r.GetInt32(1)), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "The Bellhop SQLite store's unique index refused a job whose key no active job holds; the tables may have been changed by hand.");
        return new StoredJob(holder.Id, IsCreated: false, holder.State);
    }

    /// <summary>Records the first transitions of jobs just stored, and files them in the secondary index.</summary>
    private async Task RecordCreatedAsync(Scope scope, long[] ids, JobTransitionReason reason, string node, CancellationToken ct)
    {
        await using var command = scope.Command(_sql.RecordCreated);
        Add(command.Parameters, "ids", SqliteType.Text, SqliteJson.Numbers(ids));
        Add(command.Parameters, "reason", SqliteType.Integer, (int)reason);
        Add(command.Parameters, "node", SqliteType.Text, node);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Writes one job of a bulk call as an element of <see cref="SqliteStoreSql.InsertJobs"/>'s array.</summary>
    private static void WriteBulkJob(Utf8JsonWriter writer, NewJob job, long order)
    {
        writer.WriteStartObject();
        writer.WriteString("name", job.Name);
        writer.WriteString("queue", job.Queue);
        writer.WriteNumber("priority", job.Priority);
        writer.WriteString("payload", job.Payload);
        writer.WriteNumber("order", order);
        writer.WriteNumber("maxAttempts", job.MaxAttempts);
        writer.WriteStartArray("retry");
        foreach (var delay in job.RetryDelays)
        {
            writer.WriteNumberValue(delay.Ticks);
        }

        writer.WriteEndArray();
        writer.WriteNumber("timeout", job.Timeout.Ticks);
        writer.WriteString("parentId", job.ParentId?.Value);
        writer.WriteString("traceParent", job.TraceParent);
        writer.WriteString("traceState", job.TraceState);
        writer.WriteString("uniqueKey", job.UniqueKey);
        writer.WriteString("concurrencyKey", job.ConcurrencyKey);
        writer.WriteString("rateLimitKey", job.RateLimitKey);
        writer.WriteNumber("longRunning", job.IsLongRunning ? 1 : 0);
        writer.WriteStartArray("tags");
        foreach (var tag in job.Tags)
        {
            writer.WriteStringValue(tag);
        }

        writer.WriteEndArray();
        writer.WriteString("correlationId", job.CorrelationId);
        writer.WritePropertyName("parameters");
        SqliteJson.WriteMap(writer, job.Parameters);
        writer.WriteEndObject();
    }

    /// <summary>Reads a job in the scope's transaction; null when the namespace has no job with the id.</summary>
    private async Task<JobInfo?> GetJobAsync(Scope scope, long id, CancellationToken ct)
    {
        await using var command = scope.Command(_sql.GetJobForChange);
        Add(command.Parameters, "id", SqliteType.Integer, id);
        return await ReadFirstAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves a job from <paramref name="from"/> to <paramref name="to"/> and records the transition; one entering
    /// Enqueued takes the next enqueue order. Null when the job is no longer in <paramref name="from"/>.
    /// </summary>
    private async Task<JobInfo?> MoveAsync(
        Scope scope, long id, JobState from, JobState to, JobTransitionReason reason, string node, CancellationToken ct)
    {
        JobInfo? moved;
        await using (var command = scope.Command(_sql.MoveJob))
        {
            Add(command.Parameters, "id", SqliteType.Integer, id);
            Add(command.Parameters, "from_state", SqliteType.Integer, (int)from);
            Add(command.Parameters, "to_state", SqliteType.Integer, (int)to);
            Add(command.Parameters, "enqueue_order", SqliteType.Integer, to == JobState.Enqueued
                ? await NextCounterAsync(scope, SqliteStoreSql.EnqueueOrderCounter, 1, ct).ConfigureAwait(false)
                : null);
            moved = await ReadFirstAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
        }

        if (moved is not null)
        {
            await RecordTransitionAsync(scope, id, from, to, reason, node, ct).ConfigureAwait(false);
        }

        return moved;
    }

    /// <summary>Records a transition of a job, with the failure, the claim's lease token and the failed attempt's number when given.</summary>
    private async Task RecordTransitionAsync(
        Scope scope,
        long id,
        JobState? from,
        JobState to,
        JobTransitionReason reason,
        string node,
        CancellationToken ct,
        JobFailure? failure = null,
        string? leaseToken = null,
        int? attempt = null)
    {
        await using var command = scope.Command(_sql.InsertTransition);
        var p = command.Parameters;
        Add(p, "job_id", SqliteType.Integer, id);
        Add(p, "from_state", SqliteType.Integer, (int?)from);
        Add(p, "to_state", SqliteType.Integer, (int)to);
        Add(p, "node", SqliteType.Text, node);
        Add(p, "reason", SqliteType.Integer, (int)reason);
        Add(p, "exception_type", SqliteType.Text, failure?.ExceptionType);
        Add(p, "message", SqliteType.Text, failure?.Message);
        Add(p, "stack_trace", SqliteType.Text, failure?.StackTrace);
        Add(p, "transition_lease_token", SqliteType.Text, leaseToken);
        Add(p, "transition_attempt", SqliteType.Integer, attempt);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Records the outcome of a job that is a finished job of an occurrence; does nothing for any other.</summary>
    private async Task RecordOutcomeAsync(Scope scope, long jobId, CancellationToken ct)
    {
        await using var command = scope.Command(_sql.RecordOutcome);
        Add(command.Parameters, "job_id", SqliteType.Integer, jobId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Claims an enqueued job for a node under a new lease, records the claim and the start of its rate-limit key;
    /// null when the job is no longer enqueued.
    /// </summary>
    private async Task<ClaimedJob?> TakeAsync(Scope scope, long id, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        var token = (await NextCounterAsync(scope, SqliteStoreSql.LeaseTokensCounter, 1, ct).ConfigureAwait(false))
            .ToString("D19", CultureInfo.InvariantCulture);
        (JobInfo Job, DateTimeOffset? EnqueuedAt)? taken;
        await using (var command = scope.Command(_sql.TakeJob))
        {
            Add(command.Parameters, "id", SqliteType.Integer, id);
            Add(command.Parameters, "node", SqliteType.Text, node);
            Add(command.Parameters, "lease_token", SqliteType.Text, token);
            AddTime(command.Parameters, "lease_expires_at", scope.Now + leaseDuration);
            taken = await ReadFirstValueAsync(
                command, static r => (ReadJob(r, 0), ReadOptionalTime(r, SqliteStoreSql.JobColumnCount)), ct).ConfigureAwait(false);
        }

        if (taken is not { } claimed)
        {
            return null;
        }

        await RecordTransitionAsync(scope, id, JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed, node, ct, leaseToken: token)
            .ConfigureAwait(false);
        if (claimed.Job.RateLimitKey is { } key)
        {
            await using var start = scope.Command(_sql.RecordStart);
            Add(start.Parameters, "key", SqliteType.Text, key);
            await start.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var waited = claimed.EnqueuedAt is { } since && scope.Now > since ? scope.Now - since : TimeSpan.Zero;
        return new ClaimedJob(claimed.Job, token, waited);
    }

    private async Task<ResolvedContinuations?> SucceedAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult? result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var parametersJson = ParametersJson(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        return await WriteAsync<ResolvedContinuations?>(async scope =>
        {
            await using (var command = scope.Command(result is null ? _sql.MarkJobSucceeded : _sql.MarkJobSucceededWithResult))
            {
                Add(command.Parameters, "id", SqliteType.Integer, id);
                Add(command.Parameters, "lease_token", SqliteType.Text, leaseToken);
                Add(command.Parameters, "parameters", SqliteType.Text, parametersJson);
                if (result is not null)
                {
                    Add(command.Parameters, "result", SqliteType.Text, result.Json);
                    Add(command.Parameters, "result_size", SqliteType.Integer, result.Size);
                }

                if ((await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false)).Count == 0)
                {
                    return null;
                }
            }

            await RecordTransitionAsync(scope, id, JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded, node, ct).ConfigureAwait(false);
            await RecordOutcomeAsync(scope, id, ct).ConfigureAwait(false);
            return await ResolveAsync(scope, [id], node, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves what the outcome of finished jobs decides, in the scope's transaction: their awaiting continuations, by
    /// each one's current state, then, for members, their batches with the batch continuations those release. Running
    /// it again, or for a job that is not finished, changes nothing.
    /// </summary>
    private async Task<ResolvedContinuations> ResolveAsync(Scope scope, long[] jobIds, string node, CancellationToken ct)
    {
        var ids = SqliteJson.Numbers(jobIds);
        IReadOnlyList<(long Id, JobState To, JobTransitionReason Reason)> resolutions;
        await using (var command = scope.Command(_sql.GetResolutions))
        {
            Add(command.Parameters, "ids", SqliteType.Text, ids);
            resolutions = await ReadAllAsync(
                command, static r => (r.GetInt64(0), (JobState)r.GetInt32(1), (JobTransitionReason)r.GetInt32(2)), ct).ConfigureAwait(false);
        }

        var jobs = new List<JobInfo>(resolutions.Count);
        foreach (var (id, to, reason) in resolutions)
        {
            if (await MoveAsync(scope, id, JobState.Awaiting, to, reason, node, ct).ConfigureAwait(false) is { } moved)
            {
                jobs.Add(moved);
            }
        }

        IReadOnlyList<long> batchIds;
        await using (var command = scope.Command(_sql.GetMemberBatches))
        {
            Add(command.Parameters, "ids", SqliteType.Text, ids);
            batchIds = await ReadAllAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        }

        var batches = batchIds.Count > 0 ? await MoveBatchesAsync(scope, batchIds, node, jobs, ct).ConfigureAwait(false) : [];
        return ToResolved(jobs, batches);
    }

    /// <summary>
    /// Moves each batch by its stored members, as BatchRules.Evaluate decides, and enqueues the awaiting batch
    /// continuations its new state releases, adding them to <paramref name="released"/>. Returns the batches moved.
    /// </summary>
    private async Task<IReadOnlyList<BatchInfo>> MoveBatchesAsync(
        Scope scope, IEnumerable<long> batchIds, string node, List<JobInfo> released, CancellationToken ct)
    {
        var moved = new List<BatchInfo>();
        foreach (var batchId in batchIds)
        {
            BatchState? to;
            await using (var decide = scope.Command(_sql.DecideBatch))
            {
                Add(decide.Parameters, "id", SqliteType.Integer, batchId);
                var decided = await ReadFirstValueAsync(decide, static r => (Decided: true, To: r.IsDBNull(1) ? (BatchState?)null : (BatchState)r.GetInt32(1)), ct)
                    .ConfigureAwait(false);
                to = decided?.To;
            }

            if (to is not { } state)
            {
                continue;
            }

            await using (var move = scope.Command(_sql.MoveBatch))
            {
                Add(move.Parameters, "id", SqliteType.Integer, batchId);
                Add(move.Parameters, "state", SqliteType.Integer, (int)state);
                moved.Add(await ReadSingleAsync(move, static r => ReadBatch(r, 0), ct).ConfigureAwait(false));
            }

            IReadOnlyList<long> continuations;
            await using (var find = scope.Command(_sql.GetReleasedContinuations))
            {
                Add(find.Parameters, "id", SqliteType.Integer, batchId);
                Add(find.Parameters, "state", SqliteType.Integer, (int)state);
                continuations = await ReadAllAsync(find, static r => r.GetInt64(0), ct).ConfigureAwait(false);
            }

            var reason = state == BatchState.Succeeded ? JobTransitionReason.BatchSucceeded : JobTransitionReason.BatchCompleted;
            foreach (var id in continuations)
            {
                if (await MoveAsync(scope, id, JobState.Awaiting, JobState.Enqueued, reason, node, ct).ConfigureAwait(false) is { } job)
                {
                    released.Add(job);
                }
            }
        }

        return moved;
    }

    /// <summary>
    /// Cancels the awaiting continuations of the removed jobs <paramref name="parentIds"/> and removed batches
    /// <paramref name="batchIds"/> name, run after the removal; one still stored keeps its continuations. Each comes back
    /// with the removed job or batch whose removal reached it.
    /// </summary>
    private async Task<IReadOnlyList<(JobInfo Job, long? RootJob, long? RootBatch)>> CancelOrphansAsync(
        Scope scope, long[] parentIds, long[] batchIds, string node, CancellationToken ct)
    {
        IReadOnlyList<(long Id, JobTransitionReason Reason, long? RootJob, long? RootBatch)> orphans;
        await using (var command = scope.Command(_sql.GetOrphans))
        {
            Add(command.Parameters, "parent_ids", SqliteType.Text, SqliteJson.Numbers(parentIds));
            Add(command.Parameters, "batch_ids", SqliteType.Text, SqliteJson.Numbers(batchIds));
            orphans = await ReadAllAsync(
                command,
                static r => (r.GetInt64(0), (JobTransitionReason)r.GetInt32(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2), r.IsDBNull(3) ? (long?)null : r.GetInt64(3)),
                ct).ConfigureAwait(false);
        }

        var cancelled = new List<(JobInfo, long?, long?)>(orphans.Count);
        foreach (var (id, reason, rootJob, rootBatch) in orphans)
        {
            if (await MoveAsync(scope, id, JobState.Awaiting, JobState.Cancelled, reason, node, ct).ConfigureAwait(false) is { } job)
            {
                cancelled.Add((job, rootJob, rootBatch));
            }
        }

        return cancelled;
    }

    /// <summary>Removes jobs with their history, log lines and index entries; returns them in id order.</summary>
    private async Task<IReadOnlyList<JobInfo>> RemoveJobsAsync(Scope scope, long[] ids, CancellationToken ct)
    {
        var json = SqliteJson.Numbers(ids);
        IReadOnlyList<JobInfo> removed;
        await using (var command = scope.Command(_sql.RemoveJobs))
        {
            Add(command.Parameters, "ids", SqliteType.Text, json);
            removed = await ReadAllAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
        }

        await using (var command = scope.Command(_sql.UnindexJobs))
        {
            Add(command.Parameters, "ids", SqliteType.Text, json);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return [.. removed.OrderBy(static job => ToId(job.Id))];
    }

    /// <summary>
    /// Cancels a job as <see cref="CancelJobAsync"/> does, with its awaiting continuations, in the scope's transaction.
    /// With <paramref name="onlyState"/>, a job in any other state is left as it is, as a superseding start cancels
    /// only a job still Unroutable.
    /// </summary>
    private async Task<JobCancellation?> CancelAsync(
        Scope scope, long id, string node, JobTransitionReason reason, JobState? onlyState, CancellationToken ct)
    {
        if (await GetJobAsync(scope, id, ct).ConfigureAwait(false) is not { } target)
        {
            return null;
        }

        var previous = target.State;
        var job = target;
        var changed = false;
        if (onlyState is null || previous == onlyState)
        {
            if (previous is JobState.Scheduled or JobState.Enqueued or JobState.Awaiting or JobState.Failed or JobState.Unroutable)
            {
                await using (var command = scope.Command(_sql.CancelJob))
                {
                    Add(command.Parameters, "id", SqliteType.Integer, id);
                    job = await ReadSingleAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
                }

                await RecordTransitionAsync(scope, id, previous, JobState.Cancelled, reason, node, ct).ConfigureAwait(false);
                await RecordOutcomeAsync(scope, id, ct).ConfigureAwait(false);
                changed = true;
            }
            else if (previous == JobState.Processing && !target.CancellationRequested)
            {
                await using var command = scope.Command(_sql.RequestCancellation);
                Add(command.Parameters, "id", SqliteType.Integer, id);
                job = await ReadSingleAsync(command, static r => ReadJob(r, 0), ct).ConfigureAwait(false);
                changed = true;
            }
        }

        return new JobCancellation(job, previous, changed, await ResolveAsync(scope, [id], node, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Sets a queue's pause and limit to what <paramref name="change"/> makes of the current ones. A queue that is
    /// neither paused nor limited has no row.
    /// </summary>
    private Task<bool> ChangeQueueAsync(string queue, Func<QueueSettings?, (bool IsPaused, int? Limit)> change, CancellationToken ct) =>
        WriteAsync(async scope =>
        {
            QueueSettings? current;
            await using (var read = scope.Command(_sql.GetQueue))
            {
                Add(read.Parameters, "name", SqliteType.Text, queue);
                current = await ReadFirstAsync(
                    read,
                    r => new QueueSettings { Name = queue, IsPaused = r.GetBoolean(0), ConcurrencyLimit = r.IsDBNull(1) ? null : r.GetInt32(1) },
                    ct).ConfigureAwait(false);
            }

            var (isPaused, limit) = change(current);
            if ((current?.IsPaused ?? false) == isPaused && current?.ConcurrencyLimit == limit)
            {
                return false;
            }

            var keep = isPaused || limit is not null;
            await using var write = scope.Command(keep ? _sql.UpsertQueue : _sql.DeleteQueue);
            Add(write.Parameters, "name", SqliteType.Text, queue);
            AddFlag(write.Parameters, "is_paused", isPaused);
            Add(write.Parameters, "concurrency_limit", SqliteType.Integer, limit);
            await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>
    /// Sets a key's throttle settings to what <paramref name="change"/> makes of the current ones, in one write
    /// transaction, so every claim judges the key wholly before the change or wholly after it. A key with nothing set has
    /// no row; a removed rate limit forgets the key's starts.
    /// </summary>
    private Task<bool> ChangeThrottleAsync(string key, Func<ThrottleRow, ThrottleRow> change, CancellationToken ct) =>
        WriteAsync(async scope =>
        {
            ThrottleRow current;
            await using (var read = scope.Command(_sql.GetThrottle))
            {
                Add(read.Parameters, "key", SqliteType.Text, key);
                current = await ReadFirstValueAsync(
                    read, static r => new ThrottleRow(r.IsDBNull(0) ? null : r.GetInt32(0), ReadRateLimit(r, 1)), ct).ConfigureAwait(false) ?? default;
            }

            var next = change(current);
            if (next == current)
            {
                return false;
            }

            var keep = next.ConcurrencyKeyMax is not null || next.RateLimit is not null;
            await using (var write = scope.Command(keep ? _sql.UpsertThrottle : _sql.DeleteThrottle))
            {
                Add(write.Parameters, "key", SqliteType.Text, key);
                Add(write.Parameters, "concurrency_key_max", SqliteType.Integer, next.ConcurrencyKeyMax);
                Add(write.Parameters, "rate_limit", SqliteType.Integer, next.RateLimit?.Limit);
                AddDuration(write.Parameters, "window_ticks", next.RateLimit?.Window);
                AddFlag(write.Parameters, "sliding", next.RateLimit is { } limit ? limit.Kind == RateLimitWindow.Sliding : null);
                await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (current.RateLimit is not null && next.RateLimit is null)
            {
                await using var forget = scope.Command(_sql.DeleteThrottleStarts);
                Add(forget.Parameters, "key", SqliteType.Text, key);
                await forget.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return true;
        }, ct);

    private Task<bool> ChangeIndexAsync(string sql, JobId jobId, string index, string value, CancellationToken ct) =>
        WriteAsync(async scope =>
        {
            await using var command = scope.Command(sql);
            Add(command.Parameters, "index_name", SqliteType.Text, index);
            Add(command.Parameters, "value", SqliteType.Text, value);
            Add(command.Parameters, "job_id", SqliteType.Text, jobId.Value);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, ct);

    /// <summary>The name's waiting occurrences, and its started ones whose job is still active, oldest first.</summary>
    private async Task<IReadOnlyList<OpenOccurrence>> ReadOpenOccurrencesAsync(Scope scope, string name, CancellationToken ct)
    {
        await using var command = scope.Command(_sql.GetOpenOccurrences);
        Add(command.Parameters, "name", SqliteType.Text, name);
        return await ReadAllAsync(
            command,
            static r => new OpenOccurrence(
                r.GetInt64(0),
                (RecurringOccurrenceState)r.GetInt32(1),
                r.IsDBNull(2) ? null : r.GetInt64(2),
                r.IsDBNull(3) ? null : (JobState)r.GetInt32(3)),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the occurrence and decides it by its overlap policy against the earlier occurrences of its name, as the
    /// in-memory store does, in the scope's transaction.
    /// </summary>
    private async Task<OccurrenceDecision> DecideAsync(Scope scope, NewOccurrence occurrence, string node, CancellationToken ct)
    {
        var name = occurrence.RecurringJobName;
        var scheduledFor = occurrence.ScheduledFor ?? scope.Now;
        var open = await ReadOpenOccurrencesAsync(scope, name, ct).ConfigureAwait(false);
        var inTheWay = open.Where(static o => o.IsInTheWay).ToList();
        if (inTheWay.Count == 0 || occurrence.OverlapPolicy is OverlapPolicy.Allow or OverlapPolicy.CancelPrevious)
        {
            var cancellations = new List<JobCancellation>();
            if (occurrence.OverlapPolicy == OverlapPolicy.CancelPrevious)
            {
                // A waiting occurrence in the way has no job to cancel.
                foreach (var previous in inTheWay.Where(static o => o.JobId is not null))
                {
                    if (await CancelAsync(scope, previous.JobId!.Value, node, JobTransitionReason.Cancelled, onlyState: null, ct)
                        .ConfigureAwait(false) is { } cancellation)
                    {
                        cancellations.Add(cancellation);
                    }
                }
            }

            var id = await InsertOccurrenceAsync(scope, name, RecurringOccurrenceState.Started, skipReason: null, scheduledFor, job: null, ct)
                .ConfigureAwait(false);
            var started = await StartAsync(scope, id, occurrence.Job, open, node, cancellations, ct).ConfigureAwait(false);
            return new OccurrenceDecision(Occurrence(id, name, RecurringOccurrenceState.Started, scheduledFor, started.Id, null), started, cancellations);
        }

        if (occurrence.OverlapPolicy == OverlapPolicy.Queue &&
            open.Count(static o => o.State == RecurringOccurrenceState.Waiting) < occurrence.MaxQueuedOccurrences)
        {
            var waiting = await InsertOccurrenceAsync(scope, name, RecurringOccurrenceState.Waiting, skipReason: null, scheduledFor, occurrence.Job, ct)
                .ConfigureAwait(false);
            return new OccurrenceDecision(Occurrence(waiting, name, RecurringOccurrenceState.Waiting, scheduledFor, null, null), job: null, cancellations: []);
        }

        var reason = occurrence.OverlapPolicy == OverlapPolicy.Queue ? RecurringOccurrenceSkipReason.QueueFull : RecurringOccurrenceSkipReason.Overlap;
        var skipped = await InsertOccurrenceAsync(scope, name, RecurringOccurrenceState.Skipped, reason, scheduledFor, job: null, ct).ConfigureAwait(false);
        return new OccurrenceDecision(Occurrence(skipped, name, RecurringOccurrenceState.Skipped, scheduledFor, null, reason), job: null, cancellations: []);
    }

    /// <summary>Starts the name's earliest waiting occurrence when none created before it is in the way; null when it must wait on.</summary>
    private async Task<OccurrenceDecision?> StartTurnAsync(Scope scope, string name, string node, CancellationToken ct)
    {
        var open = await ReadOpenOccurrencesAsync(scope, name, ct).ConfigureAwait(false);
        if (open.FirstOrDefault(static o => o.State == RecurringOccurrenceState.Waiting) is not { } first)
        {
            return null;
        }

        var earlier = open.Where(o => o.Id < first.Id).ToList();
        if (earlier.Exists(static o => o.IsInTheWay))
        {
            return null;
        }

        DateTimeOffset scheduledFor;
        NewJob job;
        await using (var command = scope.Command(_sql.GetWaitingOccurrenceJob))
        {
            Add(command.Parameters, "occurrence_id", SqliteType.Integer, first.Id);
            (scheduledFor, job) = await ReadSingleAsync(
                command,
                static r => (ReadTime(r, 0), new NewJob(
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetInt32(4),
                    parentId: ReadText(r, 8) is { } parent ? new JobId(parent) : null,
                    traceParent: ReadText(r, 9),
                    traceState: ReadText(r, 10),
                    maxAttempts: r.GetInt32(5),
                    retryDelays: SqliteJson.ReadTicks(r.GetString(6)),
                    timeout: ReadDuration(r, 7),
                    concurrencyKey: ReadText(r, 11),
                    rateLimitKey: ReadText(r, 12),
                    isLongRunning: r.GetBoolean(13),
                    tags: SqliteJson.ReadRequiredStrings(r.GetString(14)),
                    correlationId: ReadText(r, 15),
                    parameters: ReadParameters(r.GetString(16)))),
                ct).ConfigureAwait(false);
        }

        var cancellations = new List<JobCancellation>();
        var started = await StartAsync(scope, first.Id, job, earlier, node, cancellations, ct).ConfigureAwait(false);
        return new OccurrenceDecision(
            Occurrence(first.Id, name, RecurringOccurrenceState.Started, scheduledFor, started.Id, null), started, cancellations);
    }

    /// <summary>
    /// Enqueues the occurrence's job and records the occurrence started with it, then supersedes the Unroutable jobs of
    /// the occurrences created before it, in the scope's transaction.
    /// </summary>
    private async Task<JobInfo> StartAsync(
        Scope scope, long occurrenceId, NewJob job, IReadOnlyList<OpenOccurrence> earlier, string node, List<JobCancellation> cancellations, CancellationToken ct)
    {
        // An occurrence's job has no unique key, so the store always creates it.
        var stored = await StoreJobAsync(
            scope, job, JobState.Enqueued, JobTransitionReason.Created, scheduledAt: null, condition: null, job.ParentId?.Value, continues: null,
            batchId: null, occurrenceId, node, ct).ConfigureAwait(false);
        await using (var link = scope.Command(_sql.LinkOccurrence))
        {
            Add(link.Parameters, "occurrence_id", SqliteType.Integer, occurrenceId);
            Add(link.Parameters, "job_id", SqliteType.Integer, stored.Id);
            await link.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var started = await GetJobAsync(scope, stored.Id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The job the store just enqueued for an occurrence is not stored.");

        // Only a job still Unroutable is superseded.
        foreach (var previous in earlier.Where(static o => o.JobState == JobState.Unroutable))
        {
            if (await CancelAsync(scope, previous.JobId!.Value, node, JobTransitionReason.Superseded, JobState.Unroutable, ct)
                .ConfigureAwait(false) is { Changed: true } superseded)
            {
                cancellations.Add(superseded);
            }
        }

        return started;
    }

    /// <summary>Stores an occurrence; a waiting one with the job it enqueues when it starts, a skipped one as the name's outcome.</summary>
    private async Task<long> InsertOccurrenceAsync(
        Scope scope,
        string name,
        RecurringOccurrenceState state,
        RecurringOccurrenceSkipReason? skipReason,
        DateTimeOffset scheduledFor,
        NewJob? job,
        CancellationToken ct)
    {
        long id;
        await using (var command = scope.Command(_sql.InsertOccurrence))
        {
            var p = command.Parameters;
            Add(p, "name", SqliteType.Text, name);
            Add(p, "state", SqliteType.Integer, (int)state);
            Add(p, "skip_reason", SqliteType.Integer, (int?)skipReason);
            AddTime(p, "scheduled_for", scheduledFor);
            Add(p, "job_name", SqliteType.Text, job?.Name);
            Add(p, "payload", SqliteType.Text, job?.Payload);
            Add(p, "queue", SqliteType.Text, job?.Queue);
            Add(p, "priority", SqliteType.Integer, job?.Priority);
            Add(p, "max_attempts", SqliteType.Integer, job?.MaxAttempts);
            Add(p, "retry_delay_ticks", SqliteType.Text, job is null ? null : SqliteJson.Ticks(job.RetryDelays));
            AddDuration(p, "timeout_ticks", job?.Timeout);
            Add(p, "parent_id", SqliteType.Text, job?.ParentId?.Value);
            Add(p, "trace_parent", SqliteType.Text, job?.TraceParent);
            Add(p, "trace_state", SqliteType.Text, job?.TraceState);
            Add(p, "concurrency_key", SqliteType.Text, job?.ConcurrencyKey);
            Add(p, "rate_limit_key", SqliteType.Text, job?.RateLimitKey);
            AddFlag(p, "long_running", job?.IsLongRunning);
            Add(p, "tags", SqliteType.Text, job is null ? null : SqliteJson.Strings(job.Tags));
            Add(p, "correlation_id", SqliteType.Text, job?.CorrelationId);
            Add(p, "parameters", SqliteType.Text, job is null ? null : SqliteJson.Map(job.Parameters));
            id = await ReadSingleAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        }

        if (state == RecurringOccurrenceState.Skipped)
        {
            await RecordSkipOutcomeAsync(scope, name, id, scheduledFor, skipReason!.Value, ct).ConfigureAwait(false);
        }

        return id;
    }

    private async Task RecordSkipOutcomeAsync(
        Scope scope, string name, long occurrenceId, DateTimeOffset scheduledFor, RecurringOccurrenceSkipReason reason, CancellationToken ct)
    {
        await using var command = scope.Command(_sql.RecordSkipOutcome);
        Add(command.Parameters, "name", SqliteType.Text, name);
        Add(command.Parameters, "occurrence_id", SqliteType.Integer, occurrenceId);
        AddTime(command.Parameters, "scheduled_for", scheduledFor);
        Add(command.Parameters, "skip_reason", SqliteType.Integer, (int)reason);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Skips up to <paramref name="maxCount"/> of the name's waiting occurrences, oldest first, recording the last as its outcome.</summary>
    private async Task<IReadOnlyList<RecurringOccurrence>> SkipWaitingAsync(
        Scope scope, string name, RecurringOccurrenceSkipReason reason, int maxCount, CancellationToken ct)
    {
        IReadOnlyList<(long Id, DateTimeOffset ScheduledFor)> waiting;
        await using (var command = scope.Command(_sql.GetWaitingOccurrences))
        {
            Add(command.Parameters, "name", SqliteType.Text, name);
            Add(command.Parameters, "max_count", SqliteType.Integer, maxCount);
            waiting = await ReadAllAsync(command, static r => (r.GetInt64(0), ReadTime(r, 1)), ct).ConfigureAwait(false);
        }

        if (waiting.Count == 0)
        {
            return [];
        }

        await using (var command = scope.Command(_sql.SkipOccurrences))
        {
            Add(command.Parameters, "ids", SqliteType.Text, SqliteJson.Numbers(waiting.Select(static o => o.Id)));
            Add(command.Parameters, "skip_reason", SqliteType.Integer, (int)reason);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var last = waiting[^1];
        await RecordSkipOutcomeAsync(scope, name, last.Id, last.ScheduledFor, reason, ct).ConfigureAwait(false);
        return [.. waiting.Select(o => Occurrence(o.Id, name, RecurringOccurrenceState.Skipped, o.ScheduledFor, null, reason))];
    }

    /// <summary>Records the instants a write missed, with the occurrences it created for them as it decided them.</summary>
    private async Task<RecurringMiss> RecordMissAsync(
        Scope scope, string name, MissedInstants missed, IReadOnlyList<OccurrenceDecision> decisions, CancellationToken ct)
    {
        var occurrences = decisions.Take(missed.CatchUpOccurrences).Select(static d => d.Occurrence).ToArray();
        await using var command = scope.Command(_sql.InsertMiss);
        var p = command.Parameters;
        Add(p, "name", SqliteType.Text, name);
        AddTime(p, "first_missed", missed.First);
        AddTime(p, "last_missed", missed.Last);
        Add(p, "missed_count", SqliteType.Integer, missed.Count);
        Add(p, "dropped_count", SqliteType.Integer, missed.Dropped);
        Add(p, "dropped_by", SqliteType.Integer, (int?)missed.DroppedBy);
        Add(p, "occurrence_ids", SqliteType.Text, SqliteJson.Numbers(occurrences.Select(static o => o.Id)));
        Add(p, "occurrence_states", SqliteType.Text, SqliteJson.Numbers(occurrences.Select(static o => (long)o.State)));
        Add(p, "occurrence_skip_reasons", SqliteType.Text, SqliteJson.Numbers(occurrences.Select(static o => (long?)o.SkipReason)));
        Add(p, "occurrence_scheduled_for", SqliteType.Text, SqliteJson.Numbers(occurrences.Select(static o => o.ScheduledFor.UtcTicks)));
        Add(p, "occurrence_job_ids", SqliteType.Text,
            SqliteJson.Numbers(occurrences.Select(static o => o.JobId is { } job && TryParseId(job, out var id) ? id : (long?)null)));
        var missId = await ReadSingleAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        return new RecurringMiss
        {
            Id = missId,
            RecurringJobName = name,
            FirstMissed = missed.First,
            LastMissed = missed.Last,
            MissedCount = missed.Count,
            Occurrences = occurrences,
            DroppedCount = missed.Dropped,
            DroppedBy = missed.DroppedBy,
            RecordedAt = scope.Now,
        };
    }

    private static RecurringMiss ReadMiss(SqliteDataReader reader)
    {
        var name = reader.GetString(1);
        var ids = SqliteJson.ReadNumbers(reader.GetString(8));
        var states = SqliteJson.ReadNumbers(reader.GetString(9));
        var reasons = SqliteJson.ReadNumbers(reader.GetString(10));
        var times = SqliteJson.ReadNumbers(reader.GetString(11));
        var jobs = SqliteJson.ReadNumbers(reader.GetString(12));
        var occurrences = new RecurringOccurrence[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            occurrences[i] = Occurrence(
                ids[i]!.Value,
                name,
                (RecurringOccurrenceState)states[i]!.Value,
                new DateTimeOffset(times[i]!.Value, TimeSpan.Zero),
                jobs[i] is { } job ? ToJobId(job) : null,
                reasons[i] is { } reason ? (RecurringOccurrenceSkipReason)reason : null);
        }

        return new RecurringMiss
        {
            Id = reader.GetInt64(0),
            RecurringJobName = name,
            FirstMissed = ReadTime(reader, 2),
            LastMissed = ReadTime(reader, 3),
            MissedCount = reader.GetInt64(4),
            DroppedCount = reader.GetInt64(5),
            DroppedBy = reader.IsDBNull(6) ? null : (RecurringMissDropReason)reader.GetInt32(6),
            RecordedAt = ReadTime(reader, 7),
            Occurrences = occurrences,
        };
    }

    private static RecurringOccurrence Occurrence(
        long id, string name, RecurringOccurrenceState state, DateTimeOffset scheduledFor, JobId? jobId, RecurringOccurrenceSkipReason? skipReason) => new()
    {
        Id = id,
        RecurringJobName = name,
        State = state,
        ScheduledFor = scheduledFor,
        JobId = jobId,
        SkipReason = skipReason,
    };

    /// <summary>Why a write from <paramref name="read"/> to <paramref name="replacement"/> stops the job; null when it does not.</summary>
    private static RecurringOccurrenceSkipReason? StopReason(RecurringJobRecord read, RecurringJobRecord? replacement) =>
        replacement switch
        {
            null => RecurringOccurrenceSkipReason.Removed,
            { State: RecurringJobState.Orphaned } when read.State != RecurringJobState.Orphaned => RecurringOccurrenceSkipReason.Orphaned,
            { State: RecurringJobState.Paused } when read.State == RecurringJobState.Active => RecurringOccurrenceSkipReason.Paused,
            _ => null,
        };

    private static void AddRecurringJob(SqliteParameterCollection parameters, RecurringJobRecord job)
    {
        Add(parameters, "name", SqliteType.Text, job.Name);
        Add(parameters, "origin", SqliteType.Integer, (int)job.Origin);
        Add(parameters, "state", SqliteType.Integer, (int)job.State);
        Add(parameters, "state_before_orphan", SqliteType.Integer, (int?)job.StateBeforeOrphan);
        Add(parameters, "job_name", SqliteType.Text, job.JobName);
        Add(parameters, "schedule", SqliteType.Text, job.Schedule);
        Add(parameters, "time_mode", SqliteType.Integer, (int)job.TimeMode);
        Add(parameters, "time_zone", SqliteType.Text, job.TimeZone);
        Add(parameters, "misfire_policy", SqliteType.Integer, (int)job.MisfirePolicy);
        Add(parameters, "overlap_policy", SqliteType.Integer, (int)job.OverlapPolicy);
        Add(parameters, "orphan_policy", SqliteType.Integer, (int)job.OrphanPolicy);
        AddFlag(parameters, "allow_runtime_override", job.AllowRuntimeOverride);
        Add(parameters, "payload", SqliteType.Text, job.Payload);
        Add(parameters, "definition_hash", SqliteType.Text, job.DefinitionHash);
        AddTime(parameters, "next_run_at", job.NextRunAt);
        Add(parameters, "max_queued_occurrences", SqliteType.Integer, job.MaxQueuedOccurrences);
        Add(parameters, "max_run_all_occurrences", SqliteType.Integer, job.MaxRunAllOccurrences);
        AddTime(parameters, "active_from", job.ActiveFrom);
        AddTime(parameters, "active_until", job.ActiveUntil);
    }

    private static RecurringJobRecord ReadRecurringJob(SqliteDataReader reader) => new()
    {
        Name = reader.GetString(0),
        Origin = (RecurringJobOrigin)reader.GetInt32(1),
        State = (RecurringJobState)reader.GetInt32(2),
        StateBeforeOrphan = reader.IsDBNull(3) ? null : (RecurringJobState)reader.GetInt32(3),
        JobName = reader.GetString(4),
        Schedule = reader.GetString(5),
        TimeMode = (TimeMode)reader.GetInt32(6),
        TimeZone = ReadText(reader, 7),
        MisfirePolicy = (MisfirePolicy)reader.GetInt32(8),
        OverlapPolicy = (OverlapPolicy)reader.GetInt32(9),
        OrphanPolicy = (OrphanPolicy)reader.GetInt32(10),
        AllowRuntimeOverride = reader.GetBoolean(11),
        Payload = ReadText(reader, 12),
        DefinitionHash = ReadText(reader, 13),
        NextRunAt = ReadOptionalTime(reader, 14),
        MaxQueuedOccurrences = reader.GetInt32(15),
        MaxRunAllOccurrences = reader.GetInt32(16),
        ActiveFrom = ReadOptionalTime(reader, 17),
        ActiveUntil = ReadOptionalTime(reader, 18),
        Version = reader.GetInt64(19),
    };

    /// <summary>Reads a job from the columns <see cref="SqliteStoreSql"/> lists, starting at <paramref name="first"/>.</summary>
    private static JobInfo ReadJob(SqliteDataReader reader, int first) => new()
    {
        Id = ToJobId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        Queue = reader.GetString(first + 2),
        Priority = reader.GetInt32(first + 3),
        State = (JobState)reader.GetInt32(first + 4),
        Payload = reader.GetString(first + 5),
        CreatedAt = ReadTime(reader, first + 6),
        ScheduledAt = ReadOptionalTime(reader, first + 7),
        RetryAt = ReadOptionalTime(reader, first + 8),
        Attempt = reader.GetInt32(first + 9),
        MaxAttempts = reader.GetInt32(first + 10),
        RetryDelays = SqliteJson.ReadTicks(reader.GetString(first + 11)),
        Timeout = ReadDuration(reader, first + 12),
        LeaseOwner = ReadText(reader, first + 13),
        LeaseExpiresAt = ReadOptionalTime(reader, first + 14),
        ParentId = ReadText(reader, first + 15) is { } parentId ? new JobId(parentId) : null,
        TraceParent = ReadText(reader, first + 16),
        TraceState = ReadText(reader, first + 17),
        Parameters = ReadParameters(reader.GetString(first + 18)),
        CancellationRequested = reader.GetBoolean(first + 19),
        UniqueKey = ReadText(reader, first + 21),
        ContinuationCondition = reader.IsDBNull(first + 23) ? null : (ContinuationCondition)reader.GetInt32(first + 23),
        ConcurrencyKey = ReadText(reader, first + 24),
        RateLimitKey = ReadText(reader, first + 25),
        IsLongRunning = reader.GetBoolean(first + 26),
        BatchId = reader.IsDBNull(first + 27) ? null : ToBatchId(reader.GetInt64(first + 27)),
        Tags = SqliteJson.ReadRequiredStrings(reader.GetString(first + 28)) is { Length: > 0 } tags ? Array.AsReadOnly(tags) : JobTags.None,
        CorrelationId = ReadText(reader, first + 29),
        Progress = ReadProgress(reader, first + 30),
    };

    /// <summary>Reads a job's progress from its four columns, starting at <paramref name="first"/>; null when none was reported.</summary>
    private static JobProgress? ReadProgress(SqliteDataReader reader, int first) => reader.IsDBNull(first)
        ? null
        : new JobProgress
        {
            Fraction = reader.GetDouble(first),
            Message = ReadText(reader, first + 1),
            Attempt = reader.GetInt32(first + 2),
            ReportedAt = ReadTime(reader, first + 3),
        };

    /// <summary>Reads a log line from the columns <see cref="SqliteStoreSql.GetJobLog"/> selects for one.</summary>
    private static JobLogLine ReadLogLine(SqliteDataReader reader)
    {
        var keys = SqliteJson.ReadRequiredStrings(reader.GetString(7));
        var values = SqliteJson.ReadStrings(reader.GetString(8));
        var properties = new KeyValuePair<string, string?>[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            properties[i] = new(keys[i], values[i]);
        }

        return new JobLogLine
        {
            Attempt = reader.GetInt32(2),
            At = ReadTime(reader, 3),
            Level = (LogLevel)reader.GetInt32(4),
            Category = reader.GetString(5),
            Message = reader.GetString(6),
            Properties = properties,
            Exception = ReadText(reader, 9),
        };
    }

    /// <summary>Reads a batch from the columns <see cref="SqliteStoreSql"/> lists for one, starting at <paramref name="first"/>.</summary>
    private static BatchInfo ReadBatch(SqliteDataReader reader, int first) => new()
    {
        Id = ToBatchId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        State = (BatchState)reader.GetInt32(first + 2),
        MemberCount = reader.GetInt32(first + 3),
        CreatedAt = ReadTime(reader, first + 4),
    };

    /// <summary>Reads a job's summary from the columns <see cref="SqliteStoreSql.QueryJobs"/> selects.</summary>
    private static JobSummary ReadSummary(SqliteDataReader reader) => new()
    {
        Id = ToJobId(reader.GetInt64(0)),
        Name = reader.GetString(1),
        Queue = reader.GetString(2),
        Priority = reader.GetInt32(3),
        State = (JobState)reader.GetInt32(4),
        CreatedAt = ReadTime(reader, 5),
        ScheduledAt = ReadOptionalTime(reader, 6),
        RetryAt = ReadOptionalTime(reader, 7),
        Attempt = reader.GetInt32(8),
        MaxAttempts = reader.GetInt32(9),
        ParentId = ReadText(reader, 10) is { } parentId ? new JobId(parentId) : null,
        Progress = ReadProgress(reader, 11),
    };

    private static JobTransition ReadTransition(SqliteDataReader reader) => new()
    {
        From = reader.IsDBNull(0) ? null : (JobState)reader.GetInt32(0),
        To = (JobState)reader.GetInt32(1),
        At = ReadTime(reader, 2),
        Node = reader.GetString(3),
        Reason = (JobTransitionReason)reader.GetInt32(4),
        Failure = ReadText(reader, 5) is { } exceptionType
            ? new JobFailure(exceptionType, ReadText(reader, 6) ?? string.Empty, ReadText(reader, 7) ?? string.Empty)
            : null,
        Detachment = reader.IsDBNull(8) ? null : (AttemptDetachment)reader.GetInt32(8),
    };

    /// <summary>A rate limit from its limit, window ticks and sliding columns, starting at <paramref name="first"/>; null when none is set.</summary>
    private static RateLimit? ReadRateLimit(SqliteDataReader reader, int first) =>
        reader.IsDBNull(first)
            ? null
            : new RateLimit(
                reader.GetInt32(first),
                ReadDuration(reader, first + 1),
                reader.GetBoolean(first + 2) ? RateLimitWindow.Sliding : RateLimitWindow.Fixed);

    private static IReadOnlyDictionary<string, string> ReadParameters(string json)
    {
        var parameters = SqliteJson.ReadMap(json);
        return parameters.Count == 0 ? JobParameters.None : parameters;
    }

    /// <summary>The parameters as a JSON object, after the checks every store makes; null for none.</summary>
    private static string? ParametersJson(IReadOnlyDictionary<string, string>? parameters, string paramName)
    {
        if (parameters is null)
        {
            return null;
        }

        foreach (var (key, value) in parameters)
        {
            ArgumentNullException.ThrowIfNull(key, paramName);
            ArgumentNullException.ThrowIfNull(value, paramName);
            if ((JobParameters.FindKeyProblem(key) ?? JobParameters.FindValueProblem(value)) is { } problem)
            {
                throw new ArgumentException($"A parameter cannot be stored. {problem}", paramName);
            }
        }

        return SqliteJson.Map(parameters);
    }

    /// <summary>The ends of each finished state's retention, as UTC ticks, for <see cref="SqliteStoreSql.GetExpiredJobs"/>.</summary>
    private static void AddRetentions(
        SqliteParameterCollection parameters, DateTimeOffset now, TimeSpan succeeded, TimeSpan cancelled, TimeSpan deadLettered)
    {
        Add(parameters, "succeeded_before", SqliteType.Integer, now.UtcTicks - succeeded.Ticks);
        Add(parameters, "cancelled_before", SqliteType.Integer, now.UtcTicks - cancelled.Ticks);
        Add(parameters, "dead_lettered_before", SqliteType.Integer, now.UtcTicks - deadLettered.Ticks);
    }

    private static ResolvedContinuations ToResolved(IEnumerable<JobInfo> jobs, IReadOnlyList<BatchInfo>? batches = null)
    {
        var list = jobs.ToList();
        return list.Count == 0 && batches is not { Count: > 0 } ? ResolvedContinuations.None : new ResolvedContinuations(list, batches);
    }

    /// <exception cref="ArgumentOutOfRangeException">The store's time plus the lease is not a representable time.</exception>
    internal static void RequireLeaseFits(DateTimeOffset now, TimeSpan duration, string paramName)
    {
        if (duration > DateTimeOffset.MaxValue - now)
        {
            throw new ArgumentOutOfRangeException(paramName, duration, "The store's time plus the lease duration is not a representable time.");
        }
    }

    private static void RequireQueue(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
        {
            throw new ArgumentException($"The queue is not valid. {problem}", nameof(queue));
        }
    }

    private static void RequireThrottleKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (NewJob.FindIdentifierProblem(key, NewJob.MaxThrottleKeyLength) is { } problem)
        {
            throw new ArgumentException($"The key is not valid. {problem}", nameof(key));
        }
    }

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }

    /// <summary>
    /// A job a store write stored, or the active job that holds its unique key, with that holder's state.
    /// </summary>
    private readonly record struct StoredJob(long Id, bool IsCreated, JobState? HolderState);

    /// <summary>A throttle key's settings as its row holds them; both null when it has no row.</summary>
    private readonly record struct ThrottleRow(int? ConcurrencyKeyMax, RateLimit? RateLimit);

    /// <summary>An occurrence that a new one of its name may find in the way or supersede, with its job's state.</summary>
    private sealed record OpenOccurrence(long Id, RecurringOccurrenceState State, long? JobId, JobState? JobState)
    {
        /// <summary>Waiting, or started with an unfinished job: an Unroutable one holds nothing back.</summary>
        public bool IsInTheWay => State == RecurringOccurrenceState.Waiting || (JobState is { } state && state != Jobs.JobState.Unroutable);
    }

    /// <summary>
    /// One write's connection, transaction and time: the store's clock read once, after the write lock was taken, which
    /// every command it makes carries as <c>@now</c>, with the store's namespace as <c>@namespace</c>.
    /// </summary>
    internal sealed class Scope(SqliteJobStore store, SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset now)
    {
        public DateTimeOffset Now { get; } = now;

        /// <summary>Whether the write is to be rolled back when it returns, rather than committed.</summary>
        public bool Discarded { get; private set; }

        /// <summary>Rolls the write back when it returns: nothing it wrote is kept.</summary>
        public void Discard() => Discarded = true;

        public SqliteCommand Command(string sql)
        {
            var command = store.Command(sql, connection, transaction);
            AddTime(command.Parameters, "now", Now);
            return command;
        }
    }
}
