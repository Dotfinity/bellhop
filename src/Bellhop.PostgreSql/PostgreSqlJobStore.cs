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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql;

/// <summary>
/// The job store on PostgreSQL, through plain ADO.NET (Npgsql). Every Bellhop object lives in one schema, which
/// <see cref="MigrateAsync"/> creates and upgrades with the migrations embedded in this assembly.
/// </summary>
/// <remarks>
/// <para>
/// A store works in the namespace it was created for (<see cref="BellhopOptions.Namespace"/>), which every statement
/// takes as a parameter: it sees, claims and changes only that namespace's jobs, batches, index entries, recurring
/// jobs, dashboard API keys, node samples and dashboard launches, and judges only its nodes. Another namespace's job id
/// answers as an id never created. Queues, the maintenance pause, throttles, alerts and the notification channel are the
/// whole schema's. Job ids are unique across the schema, and so are recurring job names. An index entry is for one of the
/// namespace's own jobs: entries are keyed by index, value and job id across the schema, so one added for another
/// namespace's job id is not supported.
/// <see cref="ForNamespace"/> gives a store of another namespace over the same connections.
/// </para>
/// <para>
/// Every decision about time (due jobs, claims, leases, live nodes) uses the database's clock, <c>now()</c>, so nodes
/// whose clocks drift still agree. Times are kept at PostgreSQL's precision, microseconds: a time given with finer
/// ticks is stored truncated.
/// </para>
/// <para>
/// Job ids are the database's identity values written as 19 digits, so their ordinal order is creation order; an id
/// in any other form names no job here. Lease tokens come from a sequence and are never issued twice.
/// </para>
/// <para>
/// Migrations hold a session-level advisory lock on a connection of their own that is never pooled: a pooled
/// connection would keep its session, and the lock with it, after being returned. Closing that connection, whether the
/// call succeeded, failed or was cancelled, ends the session, and PostgreSQL releases the lock. So does a node that dies.
/// </para>
/// <para>
/// Every write that makes work available, a job entering Enqueued or a control change that may admit claims, sends a
/// NOTIFY on the channel named after the schema in its own statement or transaction, delivered when it commits; each
/// store listens on that channel (<see cref="WaitForWorkAsync"/>). A job created in the application's transaction
/// (<see cref="CreateJobInTransactionAsync"/>) notifies in that transaction, so its NOTIFY is delivered only if the
/// application commits. A unique key is enforced by a unique index over the key of the active jobs: no write decides it
/// from what it read.
/// </para>
/// </remarks>
internal sealed class PostgreSqlJobStore : IJobStore, IAsyncDisposable, IDisposable
{
    private const int IdLength = 19;

    // A statement that loses a race on the unique index to a write it could not see is run again; after this many, the
    // key is changing faster than the store can decide, and the call fails. The count is per call, so a bulk call of many
    // contended keys shares it among them.
    private const int MaxKeyAttempts = 10;

    // The unique index over the active jobs' keys (migration 3): only a violation of it is a lost race worth running again.
    private const string UniqueKeyIndex = "jobs_unique_key";

    private readonly NpgsqlDataSource _dataSource;
    private readonly NpgsqlDataSource _migrationDataSource;
    private readonly string _schema;
    private readonly StoreSql _sql;
    private readonly PostgreSqlAlertsStore _alerts;
    private readonly long _controlsKey;
    private readonly long _limitsKey;
    private readonly ILogger _logger;
    private readonly WorkListener _listener;
    private readonly NpgsqlDataSource _listenDataSource;
    private readonly string _namespace;

    // The store that created the data sources and the listener, which only it disposes; this store for that one.
    private readonly PostgreSqlJobStore _owner;

    // The stores of other namespaces over the owner's connections, one per namespace, shared by all of them.
    private readonly ConcurrentDictionary<string, PostgreSqlJobStore> _namespaces;
    private int _disposed;

    // The store's own database, read once and again after a mismatch, which a restart or a failover causes.
    private volatile DatabaseIdentity? _databaseIdentity;

    // Set while this store's last claim found no job, so the next one first asks with one cheap read whether any waits.
    private volatile bool _idle;

    // Whether this store's last claim found a job with a throttle key waiting in its queues. Concurrent claims through
    // one store may race on it; that only changes which claim statement is sent, never what a claim may take.
    private volatile bool _throttleKeysWaiting;

    /// <summary>Creates the store for a namespace. Does no I/O: the first call connects.</summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="options">The store's options.</param>
    /// <param name="loggerFactory">Creates the store's logger.</param>
    /// <param name="namespaceName">The namespace the store works in.</param>
    /// <exception cref="ArgumentException">
    /// The connection string is blank or cannot be read, or <paramref name="namespaceName"/> is not a valid namespace.
    /// </exception>
    /// <exception cref="OptionsValidationException">An option is not valid.</exception>
    public PostgreSqlJobStore(
        string connectionString, PostgreSqlStoreOptions options, ILoggerFactory loggerFactory, string namespaceName = StoreNamespace.Default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (!SchemaName.IsValid(options.Schema))
        {
            var value = options.Schema is null ? "null" : $"\"{options.Schema}\"";
            throw new OptionsValidationException(
                nameof(PostgreSqlStoreOptions),
                typeof(PostgreSqlStoreOptions),
                [
                    $"{nameof(PostgreSqlStoreOptions)}.{nameof(PostgreSqlStoreOptions.Schema)} is {value}; {SchemaName.Rule}. " +
                    $"Set it in UsePostgres to a name such as \"{SchemaName.Default}\", or leave it unset for the default.",
                ]);
        }

        // Parsed before either data source exists, so a connection string that cannot be read leaves nothing to dispose.
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };

        // Held open for good, so not pooled; keepalives tell a connection dropped on the way, such as by a NAT, from silence.
        var listening = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, KeepAlive = 30 };
        _schema = options.Schema;
        _sql = new StoreSql(_schema);
        _controlsKey = AdvisoryLockKey.Controls(_schema);
        _limitsKey = AdvisoryLockKey.ConcurrencyLimits(_schema);
        _logger = loggerFactory.CreateLogger<PostgreSqlJobStore>();
        // The store leaves no session state behind (its advisory locks end with their transactions), so a connection
        // returned to the pool needs no DISCARD ALL, which would be one more statement for every call.
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString) { NoResetOnClose = true });
        _migrationDataSource = NpgsqlDataSource.Create(unpooled);
        _alerts = new PostgreSqlAlertsStore(_dataSource, _schema, _logger);
        _listenDataSource = NpgsqlDataSource.Create(listening);
        _listener = new WorkListener(_listenDataSource, _schema, _logger);
        _namespace = namespaceName;
        _owner = this;
        _namespaces = new ConcurrentDictionary<string, PostgreSqlJobStore>(StringComparer.Ordinal);
    }

    /// <summary>A store of another namespace that shares the owner's statements, connections and listener.</summary>
    private PostgreSqlJobStore(PostgreSqlJobStore owner, string namespaceName)
    {
        _dataSource = owner._dataSource;
        _migrationDataSource = owner._migrationDataSource;
        _schema = owner._schema;
        _sql = owner._sql;
        _alerts = owner._alerts;
        _controlsKey = owner._controlsKey;
        _limitsKey = owner._limitsKey;
        _logger = owner._logger;
        _listener = owner._listener;
        _listenDataSource = owner._listenDataSource;
        _namespace = namespaceName;
        _owner = owner;
        _namespaces = owner._namespaces;
    }

    /// <summary>
    /// The store of <paramref name="namespaceName"/> over this store's connections, schema and listener: this store for
    /// its own namespace, and the same store on every call for another. Does no I/O. The store returned owns nothing:
    /// disposing it does nothing, and it works until the store this one was created from is disposed.
    /// </summary>
    /// <param name="namespaceName">The namespace.</param>
    /// <exception cref="ArgumentException"><paramref name="namespaceName"/> is not a valid namespace.</exception>
    internal PostgreSqlJobStore ForNamespace(string namespaceName)
    {
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (string.Equals(namespaceName, _namespace, StringComparison.Ordinal))
        {
            return this;
        }

        return string.Equals(namespaceName, _owner._namespace, StringComparison.Ordinal)
            ? _owner
            : _namespaces.GetOrAdd(namespaceName, static (name, owner) => new PostgreSqlJobStore(owner, name), _owner);
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command("SELECT now()");
        return await ReadSingleAsync(command, static reader => reader.GetFieldValue<DateTimeOffset>(0), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <see cref="StoreSchema.MigrationScript"/> names the <see cref="BellhopSchema.GetScript"/> call that gives the SQL
    /// from the stored version, for this store's schema.
    /// </remarks>
    public async Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int stored;
        await using (var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false))
        {
            stored = await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false);
        }

        var script = string.Create(
            CultureInfo.InvariantCulture,
            $"BellhopSchema.GetScript(\"{BellhopSchema.Postgres}\", fromVersion: {stored}, schema: \"{_schema}\") in the Bellhop.PostgreSql package");
        // Every statement of this release on jobs, batches, the index, recurring jobs or nodes names the namespace column
        // of migration 0013, every one on notification deliveries reads the columns of 0014, and every read of a job the
        // progress columns of 0015. Every alerts pass evaluates its rules on 0016's tables, every heartbeat clears 0016's
        // stop mark and every failed attempt writes 0016's attempt number, so on 15 a node would fail its heartbeats,
        // failures and checks. A dashboard that requires API keys reads 0017's table on every request with a key, so on
        // 16 it would fail each one. Every running node writes a sample to 0018's table every interval, so on 17 each of
        // its samples would fail, and a dashboard's launch page reads and writes 0019's table, so on 18 it would fail
        // every launch's record and every read of the list. 0020 only adds an index: on 19 retention finds the same jobs,
        // reading more of the table.
        return new StoreSchema(stored, EmbeddedMigrations.ExpectedVersion, script, minimumVersion: 19);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The lock is a PostgreSQL advisory lock whose key is derived from the schema's name, the one a script from
    /// <see cref="BellhopSchema.GetScript"/> also takes. Each migration runs in its own transaction with the stamp of
    /// its version, so one that is interrupted changes nothing and the next call applies it again.
    /// </remarks>
    public async Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await _migrationDataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await TakeMigrationLockAsync(connection, ct).ConfigureAwait(false);

        var stored = await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false);
        var applied = new List<SchemaMigration>();
        foreach (var migration in EmbeddedMigrations.After(stored))
        {
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var command = Command(migration.Render(_schema), connection, transaction))
            {
                // A migration may rewrite large tables: it runs until it ends or ct cancels it.
                command.CommandTimeout = 0;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            applied.Add(new SchemaMigration(migration.Version, migration.Description));
        }

        return applied;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Transactional enqueue, through an Npgsql transaction on the store's own database; notifications, through
    /// LISTEN/NOTIFY; results, kept on the job's row; and namespaces, a column of each row that has one.
    /// </remarks>
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(
            StoreCapabilities.TransactionalEnqueue | StoreCapabilities.PushNotifications | StoreCapabilities.ResultStorage |
            StoreCapabilities.Namespaces);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement decides and writes. The unique index refuses a second active job with the key; when the statement
    /// loses to a create it could not see yet, it runs again and then finds that job as the holder.
    /// </remarks>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return RunCreateJobAsync(job, node, () => Command(_sql.CreateJob), ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The transaction must be an <see cref="NpgsqlTransaction"/>. Before it writes, the store reads, in the transaction,
    /// which database its connection is on (the database's oid and the server's start time, from a catalog every role can
    /// read) and compares it with its own; a transaction on another database is refused, as its job would never reach this
    /// store's workers. That read touches no Bellhop table, so a refusal leaves the transaction usable.
    /// </para>
    /// <para>
    /// The job is written by the statement <see cref="CreateJobAsync"/> runs, except that an active holder of the key is
    /// read without a row lock, which would otherwise keep workers from changing that job until the application commits.
    /// Under <see cref="DuplicatePolicy.ReplaceSchedule"/>, moving a scheduled holder's time does lock its row until then.
    /// Under repeatable read or serializable isolation, a key taken by a transaction the application's snapshot cannot see
    /// fails with PostgreSQL's serialization error rather than finding the holder.
    /// </para>
    /// <para>
    /// The job's times (its creation, its due time from the delay, its enqueue and its first transition) are the
    /// statement's, not the transaction's start, so a delay is counted from the call; they can still precede the commit,
    /// which is when workers first see the job.
    /// </para>
    /// </remarks>
    public async Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(transaction);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (transaction is not NpgsqlTransaction npgsql)
        {
            throw new ArgumentException(
                $"The transaction is a {transaction.GetType().FullName}, but the PostgreSQL store writes only through an " +
                $"{nameof(NpgsqlTransaction)} on a connection to its own database, so nothing was written.",
                nameof(transaction));
        }

        var connection = OpenConnectionOf(npgsql);
        await RequireStoreDatabaseAsync(connection, npgsql, ct).ConfigureAwait(false);
        return await RunCreateJobAsync(job, node, () => Command(_sql.CreateJobInTransaction, connection, npgsql), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a create statement, from <paramref name="createCommand"/>, until it decides: the job created, or the holder of
    /// its key. The one statement decides and writes, so a run that loses the unique index to a create it could not see
    /// changes nothing, and the next run finds that job.
    /// </summary>
    private async Task<JobCreation> RunCreateJobAsync(NewJob job, string node, Func<NpgsqlCommand> createCommand, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            await using var command = createCommand();
            var parameters = command.Parameters;
            Add(parameters, "scheduled_at", NpgsqlDbType.TimestampTz, job.ScheduledAt);
            Add(parameters, "delay", NpgsqlDbType.Interval, job.Delay);
            Add(parameters, "name", NpgsqlDbType.Text, job.Name);
            Add(parameters, "queue", NpgsqlDbType.Text, job.Queue);
            Add(parameters, "priority", NpgsqlDbType.Integer, job.Priority);
            Add(parameters, "payload", NpgsqlDbType.Text, job.Payload);
            Add(parameters, "max_attempts", NpgsqlDbType.Integer, job.MaxAttempts);
            Add(parameters, "retry_delay_ticks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, job.RetryDelays.Select(static d => d.Ticks).ToArray());
            Add(parameters, "timeout_ticks", NpgsqlDbType.Bigint, job.Timeout.Ticks);
            Add(parameters, "parent_id", NpgsqlDbType.Text, job.ParentId?.Value);
            Add(parameters, "trace_parent", NpgsqlDbType.Text, job.TraceParent);
            Add(parameters, "trace_state", NpgsqlDbType.Text, job.TraceState);
            Add(parameters, "unique_key", NpgsqlDbType.Text, job.UniqueKey);
            AddThrottleKeys(parameters, job);
            AddLabels(parameters, job);
            Add(parameters, "replace_schedule", NpgsqlDbType.Boolean, job.DuplicatePolicy == DuplicatePolicy.ReplaceSchedule);
            Add(parameters, "node", NpgsqlDbType.Text, node);
            AddChannel(parameters);

            var row = await ReadSingleAsync(
                command,
                static reader => (
                    Fits: reader.GetBoolean(0),
                    Created: reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1),
                    Holder: reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2),
                    Rescheduled: reader.GetBoolean(3)),
                ct).ConfigureAwait(false);

            // The statement decides this without raising, so an out-of-range delay leaves the application's transaction usable.
            if (!row.Fits)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(job), job.Delay, "The store's time plus the delay is not a representable time.");
            }

            if (row.Created is { } created)
            {
                return new JobCreation(ToJobId(created), JobCreationOutcome.Created);
            }

            if (row.Holder is { } holder)
            {
                return new JobCreation(ToJobId(holder), row.Rescheduled ? JobCreationOutcome.Rescheduled : JobCreationOutcome.Duplicate);
            }
        }

        throw KeyKeptChanging();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement, with no transaction around it, decides and writes the whole call: each column is one array
    /// parameter, so a call never nears PostgreSQL's limit on the number of parameters. One parameter holds at most 1 GB,
    /// so a call whose payloads add up to more fails whole, storing nothing. When the statement loses to a create of a key
    /// it could not see yet, the unique index fails all of it, and it runs again and then finds that job as the holder; so
    /// does a statement PostgreSQL rolls back as a deadlock's victim.
    /// </remarks>
    public async Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        JobTransition.RequireNode(node, nameof(node));
        NewJob.RequireBulkEnqueue(jobs, nameof(jobs));
        ct.ThrowIfCancellationRequested();
        if (jobs.Count == 0)
        {
            return [];
        }

        var retryFrom = new int[jobs.Count];
        var retryTo = new int[jobs.Count];
        var retryDelayTicks = new long[jobs.Sum(static j => j.RetryDelays.Count)];
        var next = 0;
        for (var index = 0; index < jobs.Count; index++)
        {
            // PostgreSQL arrays count from 1, and a slice includes both ends.
            retryFrom[index] = next + 1;
            foreach (var delay in jobs[index].RetryDelays)
            {
                retryDelayTicks[next++] = delay.Ticks;
            }

            retryTo[index] = next;
        }

        var (tagFrom, tagTo, tags) = Flatten(jobs, static j => j.Tags);
        var (parameterFrom, parameterTo, parameterEntries) = Flatten(jobs, static j => j.Parameters);
        var parameterKeys = Array.ConvertAll(parameterEntries, static e => e.Key);
        var parameterValues = Array.ConvertAll(parameterEntries, static e => e.Value);

        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            await using var command = Command(_sql.CreateJobs);
            var parameters = command.Parameters;
            Add(parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.Name).ToArray());
            Add(parameters, "queues", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.Queue).ToArray());
            Add(parameters, "priorities", NpgsqlDbType.Array | NpgsqlDbType.Integer, jobs.Select(static j => j.Priority).ToArray());
            Add(parameters, "payloads", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.Payload).ToArray());
            Add(parameters, "max_attempts", NpgsqlDbType.Array | NpgsqlDbType.Integer, jobs.Select(static j => j.MaxAttempts).ToArray());
            Add(parameters, "retry_from", NpgsqlDbType.Array | NpgsqlDbType.Integer, retryFrom);
            Add(parameters, "retry_to", NpgsqlDbType.Array | NpgsqlDbType.Integer, retryTo);
            Add(parameters, "retry_delay_ticks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, retryDelayTicks);
            Add(parameters, "timeout_ticks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, jobs.Select(static j => j.Timeout.Ticks).ToArray());
            Add(parameters, "parent_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.ParentId?.Value).ToArray());
            Add(parameters, "trace_parents", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.TraceParent).ToArray());
            Add(parameters, "trace_states", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.TraceState).ToArray());
            Add(parameters, "unique_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.UniqueKey).ToArray());
            Add(
                parameters,
                "rejects_duplicate",
                NpgsqlDbType.Array | NpgsqlDbType.Boolean,
                jobs.Select(static j => j.DuplicatePolicy == DuplicatePolicy.Error).ToArray());
            Add(parameters, "concurrency_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.ConcurrencyKey).ToArray());
            Add(parameters, "rate_limit_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.RateLimitKey).ToArray());
            Add(parameters, "long_runnings", NpgsqlDbType.Array | NpgsqlDbType.Boolean, jobs.Select(static j => j.IsLongRunning).ToArray());
            Add(parameters, "tag_from", NpgsqlDbType.Array | NpgsqlDbType.Integer, tagFrom);
            Add(parameters, "tag_to", NpgsqlDbType.Array | NpgsqlDbType.Integer, tagTo);
            Add(parameters, "tags", NpgsqlDbType.Array | NpgsqlDbType.Text, tags);
            Add(parameters, "correlation_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, jobs.Select(static j => j.CorrelationId).ToArray());
            Add(parameters, "parameter_from", NpgsqlDbType.Array | NpgsqlDbType.Integer, parameterFrom);
            Add(parameters, "parameter_to", NpgsqlDbType.Array | NpgsqlDbType.Integer, parameterTo);
            Add(parameters, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, parameterKeys);
            Add(parameters, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, parameterValues);
            Add(parameters, "node", NpgsqlDbType.Text, node);
            AddChannel(parameters);

            IReadOnlyList<(long? Created, long? Holder, long? RefusedOrdinal, long? RefusedHolder)> rows;
            try
            {
                rows = await ReadAllAsync(
                    command,
                    static reader => (
                        reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0),
                        reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1),
                        reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2),
                        reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3)),
                    ct).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (IsLostKeyRace(exception))
            {
                // The key's holder committed after this statement's snapshot, or a call sharing keys was given the locks
                // first and PostgreSQL rolled this one back; the next run sees the holder.
                continue;
            }

            if (rows.Count != jobs.Count)
            {
                throw new InvalidOperationException(
                    $"A statement of the Bellhop PostgreSQL store returned {rows.Count} rows for {jobs.Count} jobs where it " +
                    "returns one per job; the schema may have been changed by hand.");
            }

            if (rows[0] is { RefusedOrdinal: { } ordinal, RefusedHolder: { } refusedHolder })
            {
                // Only a job with a unique key has a holder, so the refused job has one.
                var refused = jobs[(int)ordinal - 1];
                throw new DuplicateJobException(refused.Name, refused.UniqueKey!, ToJobId(refusedHolder));
            }

            var creations = new JobCreation[jobs.Count];
            for (var index = 0; index < rows.Count; index++)
            {
                creations[index] = rows[index] switch
                {
                    { Created: { } created } => new JobCreation(ToJobId(created), JobCreationOutcome.Created),
                    { Holder: { } holder } => new JobCreation(ToJobId(holder), JobCreationOutcome.Duplicate),
                    _ => throw new InvalidOperationException(
                        "A statement of the Bellhop PostgreSQL store neither created a job nor named the holder of its key; " +
                        "the schema may have been changed by hand."),
                };
            }

            return creations;
        }

        throw KeyKeptChanging();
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

        await using var command = Command(_sql.GetJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadJob(reader, 0) : null;
    }

    /// <inheritdoc/>
    public async Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lookAhead, TimeSpan.Zero);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.PromoteDueJobs);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(command.Parameters, "look_ahead", NpgsqlDbType.Interval, lookAhead);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        AddChannel(command.Parameters);
        var promoted = new List<JobId>();
        TimeSpan? nextDueIn = null;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                promoted.Add(ToJobId(reader.GetInt64(0)));
            }
            else if (!reader.IsDBNull(2))
            {
                nextDueIn = reader.GetFieldValue<TimeSpan>(2);
            }
        }

        return new JobPromotion(promoted, nextDueIn);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The claim holds the controls lock shared, so a change of the maintenance pause, a queue's controls or a throttle
    /// key's settings waits for it, and, when one of its queues has a concurrency limit or a job of its names with a
    /// concurrency or rate-limit key waits in one, the limits lock, so two claims never both count the same slot, key or
    /// rate free; a job with such a key is claimed only under that lock. Claims of jobs without keys from queues without
    /// limits run side by side. The job itself is taken with <c>FOR UPDATE SKIP LOCKED</c>: a job another claim has
    /// locked is skipped.
    /// After a claim that found no job, the next one first reads, in one indexed statement, whether any job of the
    /// claim's names waits in its queues, and claims only when one does, so an idle node's poll is one light query.
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        var queues = claim.Queues.ToArray();
        var names = claim.Names.ToArray();
        if (_idle)
        {
            await using var probe = Command(_sql.HasClaimableJob);
            Add(probe.Parameters, "queues", NpgsqlDbType.Array | NpgsqlDbType.Text, queues);
            Add(probe.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, names);
            if (!await ReadSingleAsync(probe, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        // Most claims judge no throttle, so they are sent without the throttle sets, which cost the claim statement's
        // planning on every call, until a claim finds a job with a throttle key waiting. That claim claims nothing and
        // is sent again whole, and so are the claims after it until one finds none waiting. A claim with a LongRunning
        // limit is always sent whole.
        var unthrottled = !_throttleKeysWaiting && claim.LongRunningLimit is null;
        var (claimed, throttleKeysWaiting, _) = await ClaimAsync(
            LimitsCommand(queues, names), TakeCommand(claim, queues, names, unthrottled), nameof(claim), claim.LeaseDuration, ct).ConfigureAwait(false);
        if (unthrottled && claimed is null && throttleKeysWaiting)
        {
            (claimed, throttleKeysWaiting, _) = await ClaimAsync(
                LimitsCommand(queues, names), TakeCommand(claim, queues, names, unthrottled: false), nameof(claim), claim.LeaseDuration, ct).ConfigureAwait(false);
        }

        _throttleKeysWaiting = throttleKeysWaiting;
        _idle = claimed is null;
        return claimed;
    }

    private NpgsqlBatchCommand LimitsCommand(string[] queues, string[] names)
    {
        var limits = BatchCommand(_sql.TakeConcurrencyLimitsIfLimited);
        Add(limits.Parameters, "limits_key", NpgsqlDbType.Bigint, _limitsKey);
        Add(limits.Parameters, "queues", NpgsqlDbType.Array | NpgsqlDbType.Text, queues);
        Add(limits.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, names);
        return limits;
    }

    private NpgsqlBatchCommand TakeCommand(JobClaim claim, string[] queues, string[] names, bool unthrottled)
    {
        var take = BatchCommand(unthrottled ? _sql.ClaimUnthrottledJob : _sql.ClaimJob);
        Add(take.Parameters, "queues", NpgsqlDbType.Array | NpgsqlDbType.Text, queues);
        Add(take.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, names);
        Add(take.Parameters, "node", NpgsqlDbType.Text, claim.Node);
        Add(take.Parameters, "lease", NpgsqlDbType.Interval, claim.LeaseDuration);
        if (!unthrottled)
        {
            Add(take.Parameters, "long_running_limit", NpgsqlDbType.Integer, claim.LongRunningLimit);
        }

        return take;
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var command = Command(_sql.RenewLease);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "lease", NpgsqlDbType.Interval, leaseDuration);
        var (fits, renewed) = await ReadSingleAsync(
            command,
            static reader => (reader.GetBoolean(0), reader.IsDBNull(1) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1)),
            ct).ConfigureAwait(false);
        return fits ? renewed : throw LeasePastLatestTime(nameof(leaseDuration), leaseDuration);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip: the mark, the resolution of the job's continuations, and the lock and move of its batch are four
    /// statements of one batch, so one implicit transaction. For a job with no continuation the resolution is one probe
    /// of the index of awaiting continuations, and for a job that is no member the batch's two statements are a probe of
    /// its row each; a member of a batch with unfinished members costs a probe of the members' index more.
    /// </remarks>
    public Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        SucceedAsync(jobId, leaseToken, node, parameters, result: null, ct);

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one round trip, with the result written by the same statement.</remarks>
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

        await using var command = Command(_sql.GetJobResult);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(1))
        {
            return null;
        }

        return reader.IsDBNull(0) ? StoredResult.Dropped(reader.GetInt64(1)) : StoredResult.Of(reader.GetString(0));
    }

    private async Task<ResolvedContinuations?> SucceedAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult? result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var (keys, values) = SplitParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var batch = _dataSource.CreateBatch();
        var mark = BatchCommand(result is null ? _sql.MarkJobSucceeded : _sql.MarkJobSucceededWithResult);
        Add(mark.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(mark.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(mark.Parameters, "node", NpgsqlDbType.Text, node);
        Add(mark.Parameters, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        Add(mark.Parameters, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, values);
        if (result is not null)
        {
            Add(mark.Parameters, "result", NpgsqlDbType.Text, result.Json);
            Add(mark.Parameters, "result_size", NpgsqlDbType.Bigint, result.Size);
        }

        batch.BatchCommands.Add(mark);
        AddResolution(batch, [id], node);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var marked = await reader.ReadAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var resolved = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
        return marked ? resolved : null;
    }

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one round trip; a retry resolves nothing.</remarks>
    public async Task<ResolvedContinuations?> MarkJobFailedAsync(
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

        var (keys, values) = SplitParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var batch = _dataSource.CreateBatch();
        var mark = BatchCommand(_sql.MarkJobFailed);
        var p = mark.Parameters;
        Add(p, "id", NpgsqlDbType.Bigint, id);
        Add(p, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(p, "node", NpgsqlDbType.Text, node);
        Add(p, "retry_delay", NpgsqlDbType.Interval, retryDelay);
        Add(p, "reason", NpgsqlDbType.Integer, (int)reason);
        Add(p, "exception_type", NpgsqlDbType.Text, failure.ExceptionType);
        Add(p, "message", NpgsqlDbType.Text, failure.Message);
        Add(p, "stack_trace", NpgsqlDbType.Text, failure.StackTrace);
        Add(p, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        Add(p, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, values);
        batch.BatchCommands.Add(mark);
        AddResolution(batch, [id], node);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var (fits, marked) = (reader.GetBoolean(0), !reader.IsDBNull(1));
        if (!fits)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retryDelay), retryDelay, "The store's time plus the retry delay is not a representable time.");
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var resolved = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
        return marked ? resolved : null;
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

        await using var command = Command(_sql.GetJobHistory);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        var history = await ReadAllAsync(command, ReadTransition, ct).ConfigureAwait(false);
        return history.Count == 0 ? null : history;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction: the move, then the resolution of the continuations and batches of the jobs it dead-lettered or
    /// cancelled, in one more round trip. A job whose row another session holds, such as one getting a continuation, is
    /// skipped and left for a later call.
    /// </remarks>
    public async Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        IReadOnlyList<JobInfo> moved;
        await using (var command = Command(_sql.RecoverExpiredLeases, connection, transaction))
        {
            Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
            Add(command.Parameters, "node", NpgsqlDbType.Text, node);
            AddChannel(command.Parameters);
            moved = await ReadAllAsync(command, static reader => ReadJob(reader, 0), ct).ConfigureAwait(false);
        }

        var finished = moved.Where(static job => job.State != JobState.Enqueued).Select(static job => ToId(job.Id)).ToArray();
        var continuations = ResolvedContinuations.None;
        if (finished.Length > 0)
        {
            await using var resolve = new NpgsqlBatch(connection, transaction);
            AddResolution(resolve, finished, node);
            await using var reader = await resolve.ExecuteReaderAsync(ct).ConfigureAwait(false);
            continuations = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new LeaseRecovery(moved, continuations);
    }

    /// <inheritdoc/>
    public async Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return false;
        }

        await using var command = Command(_sql.ReleaseJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        AddChannel(command.Parameters);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await CancelAsync(connection, transaction: null, id, node, JobTransitionReason.Cancelled, onlyState: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetCancellationRequests);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one round trip.</remarks>
    public async Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var (keys, values) = SplitParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var batch = _dataSource.CreateBatch();
        var mark = BatchCommand(_sql.MarkJobCancelled);
        var p = mark.Parameters;
        Add(p, "id", NpgsqlDbType.Bigint, id);
        Add(p, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(p, "node", NpgsqlDbType.Text, node);
        Add(p, "exception_type", NpgsqlDbType.Text, failure?.ExceptionType);
        Add(p, "message", NpgsqlDbType.Text, failure?.Message);
        Add(p, "stack_trace", NpgsqlDbType.Text, failure?.StackTrace);
        Add(p, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        Add(p, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, values);
        batch.BatchCommands.Add(mark);
        AddResolution(batch, [id], node);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var marked = await reader.ReadAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var resolved = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
        return marked ? resolved : null;
    }

    /// <inheritdoc/>
    public async Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct)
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
            return false;
        }

        await using var command = Command(_sql.RecordDetachment);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "detachment", NpgsqlDbType.Integer, (int)detachment);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement checks the state and the key and requeues. When the unique index refuses the requeue for a holder
    /// the statement could not see yet, it runs again and then refuses the job as <see cref="JobRequeueOutcome.KeyHeld"/>.
    /// </remarks>
    public async Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        JobRequeue.RequireFinished(requiredState, nameof(requiredState));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            await using var command = Command(_sql.RequeueJob);
            Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
            Add(command.Parameters, "node", NpgsqlDbType.Text, node);
            Add(command.Parameters, "required_state", NpgsqlDbType.Integer, (int?)requiredState);
            AddChannel(command.Parameters);
            try
            {
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                var job = ReadJob(reader, 1);
                var previous = (JobState)reader.GetInt32(1 + StoreSql.JobColumnCount);
                if (reader.GetBoolean(0))
                {
                    return new JobRequeue(job, previous, JobRequeueOutcome.Requeued);
                }

                var holder = reader.IsDBNull(2 + StoreSql.JobColumnCount) ? (long?)null : reader.GetInt64(2 + StoreSql.JobColumnCount);
                var stateAllows = requiredState is { } required ? previous == required : JobRequeue.IsFinished(previous);
                return stateAllows && holder is { } holderId
                    ? new JobRequeue(job, previous, JobRequeueOutcome.KeyHeld, ToJobId(holderId))
                    : new JobRequeue(job, previous, JobRequeueOutcome.StateRefused);
            }
            catch (PostgresException exception) when (IsUniqueKeyViolation(exception))
            {
                // The key's holder committed after this statement's snapshot; the next run sees it.
            }
        }

        throw KeyKeptChanging();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        // Without a tag the cursor is a bound on ids; with one, the entries are walked by their own text.
        long? afterId = query.Tag is null && page.After is { } after ? IdCursor.Above(after) : null;
        await using var command = Command(query.Tag is null
            ? _sql.QueryDeadLetteredJobs(query, query.Names?.Count ?? 0, afterId is not null)
            : _sql.QueryDeadLetteredJobsByTag);
        var p = command.Parameters;
        Add(p, "after_id", NpgsqlDbType.Bigint, afterId);
        Add(p, "after", NpgsqlDbType.Text, page.After?.Value);
        Add(p, "tag", NpgsqlDbType.Text, query.Tag);
        Add(p, "name", NpgsqlDbType.Text, query.Names?[0]);
        Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Names?.ToArray());
        Add(p, "queue", NpgsqlDbType.Text, query.Queue);
        Add(p, "from", NpgsqlDbType.TimestampTz, query.DeadLetteredFrom);
        Add(p, "before", NpgsqlDbType.TimestampTz, query.DeadLetteredBefore);
        Add(p, "size", NpgsqlDbType.Integer, page.Size);
        return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction. Its first round trip locks and removes the job and, by a second statement whose snapshot follows
    /// the lock, cancels the job's awaiting continuations; for a member, a second round trip locks its batch and moves it,
    /// as a member's finish does, since the batch is known only from the removed row. A call that finds
    /// no job, or a processing one, rolls back and changes nothing. The job's captured log lines go with its row, by the
    /// foreign key's cascade.
    /// </remarks>
    public async Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        JobInfo found;
        var cancelled = new List<JobInfo>();
        await using (var batch = new NpgsqlBatch(connection, transaction))
        {
            var delete = BatchCommand(_sql.DeleteJob);
            Add(delete.Parameters, "id", NpgsqlDbType.Bigint, id);
            Add(delete.Parameters, "job_id", NpgsqlDbType.Text, jobId.Value);
            batch.BatchCommands.Add(delete);
            batch.BatchCommands.Add(CancelOrphansCommand([id], [], node));

            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // Nothing of the job is stored; disposing the transaction undoes whatever the second statement did.
                return null;
            }

            found = ReadJob(reader, 0);
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            cancelled.AddRange((await ReadOrphansAsync(reader, ct).ConfigureAwait(false)).Select(static o => o.Job));
        }

        if (found.State == JobState.Processing)
        {
            // Left as it is, with its continuations: the second statement cancels only those of a job no longer stored.
            return new JobDeletion(found);
        }

        IReadOnlyList<BatchInfo> batches = [];
        if (BatchRules.IsMember(found.BatchId, found.ContinuationCondition) && TryParseBatchId(found.BatchId!, out var batchId))
        {
            await using var move = new NpgsqlBatch(connection, transaction);
            var locks = BatchCommand(_sql.LockGivenBatches);
            Add(locks.Parameters, "batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, new[] { batchId });
            move.BatchCommands.Add(locks);
            var moves = BatchCommand(_sql.MoveGivenBatches);
            Add(moves.Parameters, "batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, new[] { batchId });
            Add(moves.Parameters, "node", NpgsqlDbType.Text, node);
            AddChannel(moves.Parameters);
            move.BatchCommands.Add(moves);

            await using var reader = await move.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            batches = await ReadMovedBatchesAsync(reader, cancelled, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new JobDeletion(found, ToResolved(cancelled, batches));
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
    public async Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await TakeControlsExclusiveAsync(connection, transaction, ct).ConfigureAwait(false);

        int changed;
        await using (var command = Command(_sql.SetMaintenance, connection, transaction))
        {
            Add(command.Parameters, "maintenance_on", NpgsqlDbType.Boolean, maintenanceOn);
            changed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (changed == 1 && !maintenanceOn)
        {
            await NotifyWorkAsync(connection, transaction, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc/>
    public async Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetProcessingControls);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var maintenanceOn = reader.GetBoolean(0);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var queues = new List<QueueSettings>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            queues.Add(new QueueSettings
            {
                Name = reader.GetString(0),
                IsPaused = reader.GetBoolean(1),
                ConcurrencyLimit = reader.IsDBNull(2) ? null : reader.GetInt32(2),
            });
        }

        return new ProcessingControls { MaintenanceOn = maintenanceOn, Queues = queues };
    }

    /// <inheritdoc/>
    public async Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.RecordHeartbeat);
        Add(command.Parameters, "node", NpgsqlDbType.Text, heartbeat.Node);
        Add(command.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, heartbeat.Names.Order(StringComparer.Ordinal).ToArray());
        Add(command.Parameters, "recurring_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, heartbeat.RecurringJobs.Keys.ToArray());
        Add(command.Parameters, "recurring_values", NpgsqlDbType.Array | NpgsqlDbType.Text, heartbeat.RecurringJobs.Values.ToArray());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>This store returns the oldest jobs first.</remarks>
    public async Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        if (heartbeat.Names.Count == 0)
        {
            return [];
        }

        await using var command = Command(_sql.ReturnUnroutableJobs);
        Add(command.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, heartbeat.Names.ToArray());
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(command.Parameters, "node", NpgsqlDbType.Text, heartbeat.Node);
        AddChannel(command.Parameters);
        return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The sweep holds the node records in SHARE mode for its transaction: it waits for a heartbeat being written, and
    /// a heartbeat waits for it, so the marking reads every heartbeat that came before it.
    /// </remarks>
    public async Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(unroutableAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nodeLostAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection, transaction);
        var mark = BatchCommand(_sql.MarkUnroutableJobs);
        Add(mark.Parameters, "unroutable_after", NpgsqlDbType.Interval, unroutableAfter);
        Add(mark.Parameters, "node_lost_after", NpgsqlDbType.Interval, nodeLostAfter);
        Add(mark.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(mark.Parameters, "node", NpgsqlDbType.Text, node);
        batch.BatchCommands.Add(BatchCommand(_sql.LockNodesAgainstHeartbeats));
        batch.BatchCommands.Add(mark);

        var marked = new List<JobInfo>();
        await using (var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                marked.Add(ReadJob(reader, 0));
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return marked;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The store's namespace's nodes, and every node of a release before namespaces, which records none
    /// (<see cref="NodeRecord.Namespace"/> null).
    /// </remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetNodes);
        return await ReadAllAsync(command, ReadNode, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement through the index of nodes by namespace. Node ids are compared by Unicode code point, as the "C"
    /// collation orders their UTF-8 bytes.
    /// </remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetNodePage);
        Add(command.Parameters, "after", NpgsqlDbType.Text, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(command, ReadNode, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement of two backward seeks of nodes_by_heartbeat, or of nodes_heartbeat on version 19.</remarks>
    public async Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetLatestHeartbeat);
        Add(command.Parameters, "unnamed", NpgsqlDbType.Boolean, string.Equals(_namespace, StoreNamespace.Default, StringComparison.Ordinal));
        return await ReadSingleAsync(
            command, static reader => reader.IsDBNull(0) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(0), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement: a skip scan of the samples' primary key, one seek per node and one probe for a sample in the window,
    /// stopping once the page is full, merged with the nodes whose heartbeat is in the window, read through
    /// nodes_by_heartbeat. Node ids are compared by Unicode code point, the byte order of their UTF-8 text. It runs on a
    /// schema of this release, and on version 19, where the heartbeats' range is read from nodes_heartbeat.
    /// </remarks>
    public async Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetSeenNodePage);
        Add(command.Parameters, "heartbeat_since", NpgsqlDbType.TimestampTz, heartbeatSince);
        Add(command.Parameters, "sample_since", NpgsqlDbType.TimestampTz, sampleSince);
        Add(command.Parameters, "after", NpgsqlDbType.Text, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(command.Parameters, "unnamed", NpgsqlDbType.Boolean, string.Equals(_namespace, StoreNamespace.Default, StringComparison.Ordinal));
        return await ReadAllAsync(
            command,
            static reader => new SeenNode { Node = reader.GetString(0), Record = reader.IsDBNull(3) ? null : ReadNode(reader) },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetSchedulingLag);
        var (now, waitingSince) = await ReadSingleAsync(
            command,
            static reader => (reader.GetFieldValue<DateTimeOffset>(0), reader.IsDBNull(1) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1)),
            ct).ConfigureAwait(false);
        return waitingSince is { } since && now > since ? now - since : TimeSpan.Zero;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, _sql.RecurringJobsTable, ct).ConfigureAwait(false))
        {
            return [];
        }

        await using var command = Command(_sql.GetRecurringJobs, connection);
        return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobName(name);
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetRecurringJob);
        Add(command.Parameters, "name", NpgsqlDbType.Text, name);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRecurringJob(reader) : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement through the index of recurring jobs by namespace and name. Names are compared by Unicode code point,
    /// as the "C" collation orders their UTF-8 bytes.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobPage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetRecurringJobPage);
        Add(command.Parameters, "after", NpgsqlDbType.Text, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction under the name's occurrence lock, so an occurrence left waiting by a trigger that landed after the
    /// name's removal is skipped in the same step as the add. Recurring job names are unique across the schema: a name
    /// another namespace holds is refused with an <see cref="InvalidOperationException"/>, read by a second statement that
    /// sees the holder's commit, which the insert waited for.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another namespace holds the recurring job's name.</exception>
    public async Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockOccurrencesAsync(connection, transaction, job.Name, ct).ConfigureAwait(false);
        int added;
        await using (var command = Command(_sql.AddRecurringJob, connection, transaction))
        {
            AddRecurringJob(command.Parameters, job);
            added = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (added == 0)
        {
            await using var holder = Command(_sql.RecurringJobNamespace, connection, transaction);
            Add(holder.Parameters, "name", NpgsqlDbType.Text, job.Name);
            if (await holder.ExecuteScalarAsync(ct).ConfigureAwait(false) is string held &&
                !string.Equals(held, _namespace, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The recurring job \"{job.Name}\" cannot be added: recurring job names are unique across the store, and " +
                    "another application's namespace holds this one. Give the recurring job another name.");
            }
        }

        if (added == 1)
        {
            await SkipWaitingAsync(connection, transaction, job.Name, RecurringOccurrenceSkipReason.Removed, int.MaxValue, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return added == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction under an advisory lock of the recurring job's name, so the decisions for one name are made one
    /// after another on every node. Only the occurrences that can be in the way are read: the waiting ones, and the
    /// started ones whose job is still active, through an index of the active jobs of occurrences.
    /// </remarks>
    public async Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var decision = await DecideAsync(connection, transaction, occurrence, node, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return decision;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// This store goes through the names with a waiting occurrence in name order, starting or skipping each name's in a
    /// transaction of its own under the name's lock; a node that finds the turn taken by another moves on.
    /// </remarks>
    public async Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<string> names;
        await using (var command = Command(_sql.GetNamesWithWaitingOccurrences))
        {
            names = await ReadAllAsync(command, static reader => reader.GetString(0), ct).ConfigureAwait(false);
        }

        var decisions = new List<OccurrenceDecision>();
        foreach (var name in names)
        {
            if (decisions.Count == maxCount)
            {
                break;
            }

            await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await LockOccurrencesAsync(connection, transaction, name, ct).ConfigureAwait(false);
            if (!await RecurringJobExistsAsync(connection, transaction, name, ct).ConfigureAwait(false))
            {
                var skipped = await SkipWaitingAsync(
                    connection, transaction, name, RecurringOccurrenceSkipReason.Removed, maxCount - decisions.Count, ct).ConfigureAwait(false);
                decisions.AddRange(skipped.Select(static o => new OccurrenceDecision(o, job: null, cancellations: [])));
            }
            else if (await StartTurnAsync(connection, transaction, name, node, ct).ConfigureAwait(false) is { } started)
            {
                decisions.Add(started);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return decisions;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetOccurrences);
        Add(command.Parameters, "name", NpgsqlDbType.Text, recurringJobName);
        return await ReadAllAsync(
            command,
            reader => new RecurringOccurrence
            {
                Id = reader.GetInt64(0),
                RecurringJobName = recurringJobName,
                State = (RecurringOccurrenceState)reader.GetInt32(1),
                ScheduledFor = reader.GetFieldValue<DateTimeOffset>(2),
                JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
                SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, so one consistent read of the occurrences, their jobs and the jobs' histories.</remarks>
    public async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetLatestOccurrences);
        Add(command.Parameters, "name", NpgsqlDbType.Text, recurringJobName);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(
            command,
            reader => new RecurringOccurrenceRun
            {
                Occurrence = new RecurringOccurrence
                {
                    Id = reader.GetInt64(0),
                    RecurringJobName = recurringJobName,
                    State = (RecurringOccurrenceState)reader.GetInt32(1),
                    ScheduledFor = reader.GetFieldValue<DateTimeOffset>(2),
                    JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
                    SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
                },
                JobState = reader.IsDBNull(5) ? null : (JobState)reader.GetInt32(5),
                AttemptStartedAt = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                AttemptEndedAt = reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction of three statements: the first locks the expired jobs with <c>FOR UPDATE SKIP LOCKED</c>, so a job
    /// another session holds, such as one being requeued, claimed or removed by another node, or getting a continuation,
    /// is left for a later call; the second removes those still expired by what is committed once they are locked, and
    /// the third, in the same round trip, cancels the awaiting continuations of those removed. The jobs that finished
    /// longest ago go first, found through the index of transitions into a finished state, and are returned in ascending
    /// id order. Their captured log lines go with their rows, by the foreign key's cascade.
    /// </remarks>
    public async Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        IReadOnlyList<long> locked;
        await using (var command = Command(_sql.LockExpiredJobs, connection, transaction))
        {
            AddRetentions(command.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
            Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
            locked = await ReadAllAsync(command, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
        }

        var removed = new List<JobInfo>();
        var cancelled = new List<JobInfo>();
        if (locked.Count > 0)
        {
            var ids = locked.ToArray();
            await using var batch = new NpgsqlBatch(connection, transaction);
            var remove = BatchCommand(_sql.RemoveExpiredJobs);
            AddRetentions(remove.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
            Add(remove.Parameters, "ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, ids);
            batch.BatchCommands.Add(remove);
            batch.BatchCommands.Add(CancelOrphansCommand(ids, [], node));

            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                removed.Add(ReadJob(reader, 0));
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            cancelled.AddRange((await ReadOrphansAsync(reader, ct).ConfigureAwait(false)).Select(static o => o.Job));
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new JobRemoval(removed, ToResolved(cancelled));
    }

    private static void AddRetentions(NpgsqlParameterCollection parameters, TimeSpan succeeded, TimeSpan cancelled, TimeSpan deadLettered)
    {
        Add(parameters, "succeeded_retention", NpgsqlDbType.Interval, succeeded);
        Add(parameters, "cancelled_retention", NpgsqlDbType.Interval, cancelled);
        Add(parameters, "dead_lettered_retention", NpgsqlDbType.Interval, deadLettered);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetLastOutcome);
        Add(command.Parameters, "name", NpgsqlDbType.Text, recurringJobName);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadOutcome(reader) : null;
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

        await using var command = Command(_sql.GetLastOutcomes);
        Add(command.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, names.ToArray());
        var outcomes = await ReadAllAsync(command, static reader => (Name: reader.GetString(6), Outcome: ReadOutcome(reader)), ct).ConfigureAwait(false);
        return outcomes.ToDictionary(o => o.Name, o => o.Outcome, StringComparer.Ordinal);
    }

    private static RecurringJobOutcome ReadOutcome(NpgsqlDataReader reader) => new()
    {
        Kind = (RecurringJobOutcomeKind)reader.GetInt32(0),
        OccurrenceId = reader.GetInt64(1),
        ScheduledFor = reader.GetFieldValue<DateTimeOffset>(2),
        JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
        SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
        At = reader.GetFieldValue<DateTimeOffset>(5),
    };

    /// <inheritdoc/>
    /// <remarks>One statement on the index of the active jobs' NextRunAt, decided by the database's clock.</remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetDueRecurringJobs);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction. It takes the name's occurrence lock, and for a trigger the controls lock shared first, as a
    /// claim does, so a change of the maintenance pause waits for it. Its first statement is the compare-and-set on the
    /// version read and on the database's <c>now()</c> being earlier than <see cref="RecurringJobWrite.LandsBefore"/>,
    /// and for a trigger on maintenance being off and the NextRunAt read having come; a write that loses ends the
    /// transaction with nothing changed. The skips of a write that stops the job, the trigger's occurrences and the
    /// miss record follow in the same transaction.
    /// </remarks>
    public async Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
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
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (write.IsTrigger)
        {
            await using var controls = Command(_sql.TakeControlsShared, connection, transaction);
            Add(controls.Parameters, "controls_key", NpgsqlDbType.Bigint, _controlsKey);
            await controls.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await LockOccurrencesAsync(connection, transaction, read.Name, ct).ConfigureAwait(false);
        RecurringJobRecord? written = null;
        await using (var command = Command(replacement is null ? _sql.RemoveRecurringJob : _sql.ReplaceRecurringJob, connection, transaction))
        {
            if (replacement is null)
            {
                Add(command.Parameters, "name", NpgsqlDbType.Text, read.Name);
            }
            else
            {
                AddRecurringJob(command.Parameters, replacement);
                Add(command.Parameters, "is_trigger", NpgsqlDbType.Boolean, write.IsTrigger);
                Add(command.Parameters, "read_next_run_at", NpgsqlDbType.TimestampTz, read.NextRunAt?.ToUniversalTime());
            }

            Add(command.Parameters, "read_version", NpgsqlDbType.Bigint, read.Version);
            Add(command.Parameters, "lands_before", NpgsqlDbType.TimestampTz, write.LandsBefore);
            if (replacement is null)
            {
                if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    return null;
                }
            }
            else if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long version)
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
            await SkipWaitingAsync(connection, transaction, read.Name, reason, int.MaxValue, ct).ConfigureAwait(false);
        }

        var decisions = new List<OccurrenceDecision>(write.Occurrences.Count);
        foreach (var occurrence in write.Occurrences)
        {
            decisions.Add(await DecideAsync(connection, transaction, occurrence, node, ct).ConfigureAwait(false));
        }

        var miss = write.Missed is { } missed
            ? await RecordMissAsync(connection, transaction, read.Name, missed, decisions, ct).ConfigureAwait(false)
            : null;
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new RecurringJobWriteResult(written, decisions, miss);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetMisses);
        Add(command.Parameters, "after", NpgsqlDbType.Bigint, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(command, ReadMiss, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>This store removes the oldest records first; a record another caller is removing is skipped, not waited for.</remarks>
    public async Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.RemoveExpiredMisses);
        Add(command.Parameters, "retention", NpgsqlDbType.Interval, retention);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// As <see cref="ClaimJobAsync"/>, the claim holds the controls lock shared, and the limits lock when the job's
    /// queue has a concurrency limit or the job has a concurrency or rate-limit key, so two claims never both count the
    /// same slot, key or rate free. The job is judged and claimed, its start recorded and the outcome returned in one
    /// statement. A job another session has locked, to claim, cancel, requeue or delete it, is not waited for: the call
    /// claims nothing and answers <see cref="JobClaimByIdOutcome.NotEnqueued"/>.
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

        var limits = BatchCommand(_sql.TakeConcurrencyLimitsIfLimitedForJob);
        Add(limits.Parameters, "limits_key", NpgsqlDbType.Bigint, _limitsKey);
        Add(limits.Parameters, "id", NpgsqlDbType.Bigint, id);
        var take = BatchCommand(_sql.ClaimJobById);
        Add(take.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(take.Parameters, "node", NpgsqlDbType.Text, node);
        Add(take.Parameters, "lease", NpgsqlDbType.Interval, leaseDuration);
        var (claimed, _, outcome) = await ClaimAsync(limits, take, nameof(leaseDuration), leaseDuration, ct).ConfigureAwait(false);
        return claimed is null ? new JobClaimById(outcome ?? JobClaimByIdOutcome.NotEnqueued) : new JobClaimById(claimed);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetQueueDepths);
        var depths = await ReadAllAsync(command, static reader => (Queue: reader.GetString(0), Count: reader.GetInt64(1)), ct).ConfigureAwait(false);
        return depths.ToDictionary(depth => depth.Queue, depth => depth.Count, StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement. It walks the queues that hold an enqueued job of any namespace through the claim's index, one entry
    /// per queue, keeping the namespace's, so it reads past the queues only other namespaces use between the page's
    /// queues; each listed queue's depth counts its enqueued jobs of the namespace. Names are compared by Unicode code
    /// point, as the "C" collation orders their UTF-8 bytes.
    /// </remarks>
    public async Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateQueuePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetQueuePage);
        Add(command.Parameters, "after", NpgsqlDbType.Text, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(
            command,
            static reader => new QueueSummary
            {
                Name = reader.GetString(0),
                Depth = reader.GetInt64(1),
                IsPaused = reader.GetBoolean(2),
                ConcurrencyLimit = reader.IsDBNull(3) ? null : reader.GetInt32(3),
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The first call opens the store's listening connection, which runs LISTEN on the channel named after the schema;
    /// a write that makes work available sends NOTIFY on it. Every namespace of the schema shares the channel, so a write
    /// in another namespace wakes the call too, and the claim after it finds nothing. While that connection is lost, the
    /// call waits for nothing but <paramref name="ct"/>, and each later call tries to connect again.
    /// </remarks>
    public Task WaitForWorkAsync(CancellationToken ct) => _listener.WaitAsync(ct);

    /// <inheritdoc/>
    public async Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetJobCounts);
        Add(command.Parameters, "window", NpgsqlDbType.Interval, window);
        var rows = await ReadAllAsync(
            command,
            static reader => (
                At: reader.GetFieldValue<DateTimeOffset>(0),
                Succeeded: reader.GetInt64(1),
                FailedAttempts: reader.GetInt64(2),
                State: reader.IsDBNull(3) ? (JobState?)null : (JobState)reader.GetInt32(3),
                Count: reader.IsDBNull(4) ? 0 : reader.GetInt64(4)),
            ct).ConfigureAwait(false);

        var byState = Enum.GetValues<JobState>().ToDictionary(static state => state, static _ => 0L);
        foreach (var row in rows)
        {
            if (row.State is { } state)
            {
                byState[state] = row.Count;
            }
        }

        var first = rows[0];
        return new JobCounts(first.At, window, byState, first.Succeeded, first.FailedAttempts);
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

        await using var command = Command(byIndex ? _sql.QueryJobsByIndex : _sql.QueryJobs(query, query.Names?.Count ?? 0, afterId is not null));
        var p = command.Parameters;
        if (!byIndex)
        {
            Add(p, "after_id", NpgsqlDbType.Bigint, afterId);
            Add(p, "name", NpgsqlDbType.Text, query.Names?[0]);
        }
        else
        {
            // A correlation id usually names one flow of jobs, fewer than share a tag, so its entries are the ones walked.
            var (index, value, alsoIndex, alsoValue) = query.CorrelationId is { } correlationId
                ? (IJobIndex.CorrelationIdIndex, correlationId, IJobIndex.TagIndex, query.Tag)
                : (IJobIndex.TagIndex, query.Tag!, IJobIndex.CorrelationIdIndex, null);
            Add(p, "index_name", NpgsqlDbType.Text, index);
            Add(p, "value", NpgsqlDbType.Text, value);
            Add(p, "also_index", NpgsqlDbType.Text, alsoIndex);
            Add(p, "also_value", NpgsqlDbType.Text, alsoValue);
            Add(p, "after", NpgsqlDbType.Text, page.After?.Value);
        }

        Add(p, "state", NpgsqlDbType.Integer, (int?)query.State);
        Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Names?.ToArray());
        Add(p, "queue", NpgsqlDbType.Text, query.Queue);
        Add(p, "parent_id", NpgsqlDbType.Text, query.ParentId?.Value);
        Add(p, "from", NpgsqlDbType.TimestampTz, query.CreatedFrom);
        Add(p, "before", NpgsqlDbType.TimestampTz, query.CreatedBefore);
        Add(p, "size", NpgsqlDbType.Integer, page.Size);
        return await ReadAllAsync(command, ReadSummary, ct).ConfigureAwait(false);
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
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => _alerts.GetLeaseAsync(ct);

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        _alerts.PublishRulesAsync(leaseToken, rules, ct);

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => _alerts.GetRulesAsync(ct);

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
    /// One transaction, on the lease row's FOR UPDATE lock. Events are found through migration 16's partial indexes and
    /// positioned by their inserting transaction's id; one is read only once every transaction below it has ended, so an
    /// open write transaction anywhere on the server delays, and never loses, the events after it. Failure rates are
    /// counted from the store's first evaluation of a failure rate on, in whole minutes, so a window's start may be up to a
    /// minute late, a transition that commits after a later one was counted is not counted, and a job removed after its
    /// attempts were counted still counts in the window. An occurrence's start whose occurrence is no longer stored fires
    /// nothing.
    /// </remarks>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        _alerts.EvaluateRuleAsync(leaseToken, evaluation, ct);

    /// <inheritdoc/>
    public async Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.RecordNodeStopped);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One insert decides and writes: the table's primary key holds a name and its unique constraint a hash, each per
    /// namespace, and the insert does nothing when either is taken. Times are kept at microseconds, truncated.
    /// </remarks>
    public async Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct)
    {
        NewApiKey.Validate(key, nameof(key));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.CreateApiKey);
        var p = command.Parameters;
        Add(p, "name", NpgsqlDbType.Text, key.Name);
        Add(p, "key_hash", NpgsqlDbType.Text, key.KeyHash);
        Add(p, "scope", NpgsqlDbType.Integer, (int)key.Scope);
        Add(p, "created_by", NpgsqlDbType.Text, key.CreatedBy);
        Add(p, "dashboard", NpgsqlDbType.Text, key.Dashboard);
        Add(p, "created_at", NpgsqlDbType.TimestampTz, key.CreatedAt.ToUniversalTime());
        Add(p, "expires_at", NpgsqlDbType.TimestampTz, key.ExpiresAt?.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        NewApiKey.RequireKeyHash(keyHash, nameof(keyHash));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.FindApiKey);
        Add(command.Parameters, "key_hash", NpgsqlDbType.Text, keyHash);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadApiKey(reader) : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetApiKeys);
        return await ReadAllAsync(command, ReadApiKey, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement through the primary key.</remarks>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateApiKeyPage(dashboard, after, maxCount);
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetApiKeyPage);
        Add(command.Parameters, "dashboard", NpgsqlDbType.Text, dashboard);
        Add(command.Parameters, "after", NpgsqlDbType.Text, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(command, ReadApiKey, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.FindApiKeyByName);
        Add(command.Parameters, "name", NpgsqlDbType.Text, name);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadApiKey(reader) : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement changes the key only while it is active and answers the outcome; a concurrent revocation or expiry
    /// of the key is waited for and then judged on the state it left.
    /// </remarks>
    public async Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.RevokeApiKey);
        Add(command.Parameters, "name", NpgsqlDbType.Text, name);
        return await ReadSingleAsync(command, static reader => (ApiKeyRevocationOutcome)reader.GetInt32(0), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One update marks the keys, each only while it is active, so concurrent calls and revocations change each key once.
    /// <paramref name="now"/> is compared at microseconds, truncated, as the expiries are kept.
    /// </remarks>
    public async Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.ExpireApiKeys);
        Add(command.Parameters, "now", NpgsqlDbType.TimestampTz, now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One insert that does nothing when the namespace holds a sample of the node and time, the table's primary key: it
    /// waits for a concurrent insert of them to commit and then gives way. The time is kept at microseconds, truncated.
    /// </remarks>
    public async Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        NodeSample.Validate(sample, nameof(sample));
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.WriteNodeSample);
        var p = command.Parameters;
        Add(p, "node", NpgsqlDbType.Text, sample.Node);
        Add(p, "taken_at", NpgsqlDbType.TimestampTz, sample.TakenAt.ToUniversalTime());
        Add(p, "cpu", NpgsqlDbType.Double, sample.Cpu);
        Add(p, "working_set", NpgsqlDbType.Bigint, sample.WorkingSet);
        Add(p, "gc_heap", NpgsqlDbType.Bigint, sample.GcHeap);
        Add(p, "thread_pool_queue", NpgsqlDbType.Bigint, sample.ThreadPoolQueue);
        Add(p, "in_flight", NpgsqlDbType.Integer, sample.InFlight);
        Add(p, "concurrency", NpgsqlDbType.Integer, sample.Concurrency);
        Add(p, "worker_utilisation", NpgsqlDbType.Double, sample.WorkerUtilisation);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks><paramref name="since"/> is compared at microseconds, truncated, as the times are kept.</remarks>
    public async Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = Command(_sql.GetNodeSamples);
        Add(command.Parameters, "since", NpgsqlDbType.TimestampTz, since.ToUniversalTime());
        return await ReadAllAsync(command, ReadNodeSample, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement, a range of the samples' primary key per node. <paramref name="since"/> is compared at microseconds,
    /// truncated, as the times are kept.
    /// </remarks>
    public async Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        var named = StorePages.ValidateNodes(nodes, nameof(nodes));
        ct.ThrowIfCancellationRequested();
        if (named.Count == 0)
        {
            return [];
        }

        await using var command = Command(_sql.GetSamplesOfNodes);
        Add(command.Parameters, "since", NpgsqlDbType.TimestampTz, since.ToUniversalTime());
        Add(command.Parameters, "nodes", NpgsqlDbType.Array | NpgsqlDbType.Text, named.ToArray());
        return await ReadAllAsync(command, ReadNodeSample, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One delete of the oldest samples it locks, passing over those a concurrent removal holds, so callers on any nodes
    /// remove disjoint samples. <paramref name="before"/> is compared at microseconds, truncated, as the times are kept.
    /// </remarks>
    public async Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.RemoveNodeSamples);
        Add(command.Parameters, "before", NpgsqlDbType.TimestampTz, before.ToUniversalTime());
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip, one transaction: the namespace's launches lock, held to its end, then the insert, whose identity
    /// is drawn under the lock, then the removal, which reads every record the lock made it wait for. The time is kept at
    /// microseconds, truncated.
    /// </remarks>
    public async Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        NewLaunch.Validate(launch, nameof(launch));
        long? jobId = null;
        if (launch.JobId is { } given)
        {
            jobId = TryParseId(given, out var id) ? id : throw NewLaunch.ForeignJobId(nameof(launch));
        }

        NewLaunch.RequireKeep(keep, nameof(keep));
        ct.ThrowIfCancellationRequested();

        await using var batch = _dataSource.CreateBatch();
        var take = BatchCommand(_sql.TakeLaunchesLock);
        Add(take.Parameters, "launches_key", NpgsqlDbType.Bigint, AdvisoryLockKey.Launches(_schema, _namespace));
        batch.BatchCommands.Add(take);

        var insert = BatchCommand(_sql.InsertLaunch);
        var p = insert.Parameters;
        Add(p, "kind", NpgsqlDbType.Integer, (int)launch.Kind);
        Add(p, "job_name", NpgsqlDbType.Text, launch.JobName);
        Add(p, "job_id", NpgsqlDbType.Bigint, jobId);
        Add(p, "recurring_job_name", NpgsqlDbType.Text, launch.RecurringJobName);
        Add(p, "launched_by", NpgsqlDbType.Text, launch.LaunchedBy);
        Add(p, "launched_at", NpgsqlDbType.TimestampTz, launch.LaunchedAt.ToUniversalTime());
        batch.BatchCommands.Add(insert);

        var prune = BatchCommand(_sql.PruneLaunches);
        Add(prune.Parameters, "keep", NpgsqlDbType.Integer, keep);
        batch.BatchCommands.Add(prune);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var recorded = await reader.ReadAsync(ct).ConfigureAwait(false)
            ? reader.GetInt64(0)
            : throw new InvalidOperationException("The launch's insert returned no id.");

        // The removal's result, so a failure of it is thrown here rather than lost in the reader's disposal.
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        return recorded;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetLaunches);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(command, ReadLaunch, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement. Tags are in the order of their UTF-8 bytes (the "C" collation), and a page's cursor is its last
    /// tag. A page reads each of its tags' entries and probes each entry's job, so its cost follows its tags' entries,
    /// however many jobs the store holds.
    /// </remarks>
    public async Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetTagSummaries);
        Add(command.Parameters, "after", NpgsqlDbType.Text, page.After);
        Add(command.Parameters, "size", NpgsqlDbType.Integer, page.Size);
        var rows = await ReadAllAsync(
            command,
            static reader => new TagSummary
            {
                Tag = reader.GetString(0),
                Jobs = reader.GetInt64(1),
                Succeeded = reader.GetInt64(2),
                DeadLettered = reader.GetInt64(3),
            },
            ct).ConfigureAwait(false);

        // The statement adds the tag after the page, uncounted, when one follows.
        var tags = rows.Count > page.Size ? rows.Take(page.Size).ToArray() : rows;
        return new TagSummaryList { Tags = tags, Next = rows.Count > page.Size ? tags[^1].Tag : null };
    }

    /// <inheritdoc/>
    /// <remarks>One statement. Waiting jobs are counted among every enqueued job of the namespace.</remarks>
    public async Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        ThrottleKeyState.ValidateRead(after, maxCount);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.GetThrottleKeys);
        Add(command.Parameters, "after", NpgsqlDbType.Text, after);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(
            command,
            static reader => new ThrottleKeyState
            {
                Key = reader.GetString(0),
                ConcurrencyKeyMax = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                RateLimit = ReadRateLimit(reader, 2),
                Running = reader.GetInt64(5),
                Holders = [.. reader.GetFieldValue<long[]>(6).Select(ToJobId)],
                Waiting = reader.GetInt64(7),
                WaitingSince = ReadTime(reader, 8),
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction. It first locks the parent FOR SHARE, with its ancestors while they are awaiting continuations,
    /// root first: a finish, cancel, delete or removal of any of them waits for the add to commit, and the parent's state
    /// cannot change before it does. The continuation's state is then decided from the parent's locked state, and its
    /// unique key by the unique index, as <see cref="CreateJobAsync"/> decides it.
    /// </remarks>
    public async Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct)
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
            return null;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await LockContinuationParentAsync(connection, transaction, parent, ct).ConfigureAwait(false) is not { } parentState)
        {
            // Nothing was written; disposing the transaction rolls it back.
            return null;
        }

        var (state, reason) = ContinuationRules.Resolve(parentState, condition) ?? (JobState.Awaiting, JobTransitionReason.Created);
        var stored = await CreateStoredJobAsync(
            connection, transaction, job, state, reason, condition, parentId.Value, continues: parent, node, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return stored.IsCreated
            ? new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created, state)
            : new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction, so no claimer sees the first step before the commit, which also delivers its notification. A
    /// step that continues the holder of a duplicate key locks the holder as <see cref="CreateContinuationAsync"/> locks a
    /// parent, and takes its state from the holder's locked state. When that holder is gone by then, or the transaction
    /// deadlocks with another one creating the same keys in another order, the whole chain is rolled back and created
    /// again, at most a few times.
    /// </remarks>
    public async Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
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
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            try
            {
                if (await TryCreateChainAsync(steps, node, ct).ConfigureAwait(false) is { } creations)
                {
                    return creations;
                }
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                // PostgreSQL rolled this chain back so that a chain waiting on its keys could go on; it runs again.
            }
        }

        throw KeyKeptChanging();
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
        await using var command = Command(_sql.GetThrottles);
        var settings = await ReadAllAsync(
            command,
            static reader => new ThrottleSettings
            {
                Key = reader.GetString(0),
                ConcurrencyKeyMax = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                RateLimit = ReadRateLimit(reader, 2),
            },
            ct).ConfigureAwait(false);

        // The "C" collation orders by UTF-8 bytes, which puts a surrogate pair before U+E000 to U+FFFF; ordinal
        // order is by UTF-16 code units.
        return [.. settings.OrderBy(static s => s.Key, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction, so no claimer sees a member before the commit, which also delivers the members' notification. The
    /// batch row is written first, then the members, each by the statement a chain step is stored with, sent together in
    /// one round trip, then the continuations with the batch's member count and state in another: so four round trips
    /// with the commit, however many jobs the batch has. Each job's key is decided by the unique index against the
    /// active jobs, the batch's earlier jobs among them. When a job loses the index to a create it could not see, or the
    /// transaction deadlocks with another one creating the same keys in another order, the whole batch is rolled back
    /// and created again, at most a few times.
    /// </remarks>
    public async Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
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
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            try
            {
                if (await TryCreateBatchAsync(batch, node, ct).ConfigureAwait(false) is { } creation)
                {
                    return creation;
                }
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                // PostgreSQL rolled this batch back so that a writer waiting on its keys could go on; it runs again.
            }
        }

        throw KeyKeptChanging();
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

        await using var command = Command(_sql.GetBatch);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadBatch(reader, 0) : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// One transaction of two round trips and the commit. The first picks the batches that qualify, lowest id first, as
    /// many as fit, and locks only those and their stored members, with <c>FOR UPDATE SKIP LOCKED</c>: every other write
    /// locks a member before its batch, so removal, which locks them the other way round, never waits for either. A
    /// batch whose row or member another session holds, such as one being requeued, is left for a later call: the pick's
    /// locks are released by rolling back to a savepoint, and the batches after it are picked instead, one more round
    /// trip each time, at most a few times. The second locks the batches' awaiting batch continuations, then removes each
    /// batch still qualifying by what is committed once its rows are locked, with its members, and cancels the
    /// continuations of both, as <see cref="DeleteJobAsync"/> does.
    /// </para>
    /// <para>
    /// The whole call is one transaction, so its batches are removed together, however many members they have.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // A batch that cannot be locked whole now is skipped, and the batches after it are picked instead. The locks of
        // a pick that failed are released by rolling back to the savepoint taken before it, so the call holds only the
        // rows of the batches it removes.
        var skipped = new List<long>();
        List<(long Id, long[] Locked)> taken = [];
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            IReadOnlyList<(long Id, long Stored, bool BatchLocked, long[] Locked)> picked;
            await using (var batch = new NpgsqlBatch(connection, transaction))
            {
                if (attempt > 1)
                {
                    batch.BatchCommands.Add(BatchCommand("ROLLBACK TO SAVEPOINT removal"));
                }

                batch.BatchCommands.Add(BatchCommand("SAVEPOINT removal"));
                var pick = BatchCommand(_sql.LockRemovableBatches);
                AddRetentions(pick.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
                Add(pick.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
                Add(pick.Parameters, "skipped", NpgsqlDbType.Array | NpgsqlDbType.Bigint, skipped.ToArray());
                batch.BatchCommands.Add(pick);

                var rows = new List<(long, long, bool, long[])>();
                await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetBoolean(2), reader.GetFieldValue<long[]>(3)));
                }

                picked = rows;
            }

            // A batch whose row or a member was skipped, or with a member deleted since the snapshot, cannot go whole.
            taken = [.. picked.Where(static b => b.BatchLocked && b.Locked.Length == b.Stored).Select(static b => (b.Id, b.Locked))];
            var blocked = picked.Where(static b => !b.BatchLocked || b.Locked.Length != b.Stored).Select(static b => b.Id).ToList();
            if (blocked.Count == 0 || attempt == MaxKeyAttempts)
            {
                // On the last attempt the blocked batches' partial locks stay until the commit; they are few and brief.
                break;
            }

            skipped.AddRange(blocked);
        }

        if (taken.Count == 0)
        {
            return [];
        }

        var batchIds = taken.Select(static b => b.Id).ToArray();
        var memberIds = taken.SelectMany(static b => b.Locked).ToArray();
        var removals = new List<(BatchInfo Batch, List<JobInfo> Members, List<JobInfo> Continuations)>();
        var byId = new Dictionary<long, int>();
        var batchOfMember = new Dictionary<long, long>();
        await using (var batch = new NpgsqlBatch(connection, transaction))
        {
            var locks = BatchCommand(_sql.LockBatchContinuations);
            Add(locks.Parameters, "batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, batchIds);
            batch.BatchCommands.Add(locks);
            var remove = BatchCommand(_sql.RemoveBatches);
            Add(remove.Parameters, "batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, batchIds);
            AddRetentions(remove.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
            batch.BatchCommands.Add(remove);
            batch.BatchCommands.Add(CancelOrphansCommand(memberIds, batchIds, node));

            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                if (!byId.TryGetValue(id, out var index))
                {
                    index = removals.Count;
                    byId.Add(id, index);
                    removals.Add((ReadBatch(reader, 0), [], []));
                }

                if (!reader.IsDBNull(StoreSql.BatchColumnCount))
                {
                    var member = ReadJob(reader, StoreSql.BatchColumnCount);
                    removals[index].Members.Add(member);
                    batchOfMember.Add(ToId(member.Id), id);
                }
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            foreach (var (job, rootJob, rootBatch) in await ReadOrphansAsync(reader, ct).ConfigureAwait(false))
            {
                var root = rootBatch ?? batchOfMember[rootJob!.Value];
                removals[byId[root]].Continuations.Add(job);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return removals.ConvertAll(r => new BatchRemoval(r.Batch, r.Members, ToResolved(r.Continuations)));
    }

    /// <summary>
    /// Stores the batch in one transaction of its own and commits it; returns what it did, with nothing stored when a
    /// job under <see cref="DuplicatePolicy.Error"/> found its key held, or null, with nothing stored, when a job lost the
    /// unique index to a create it could not see.
    /// </summary>
    private async Task<BatchCreation?> TryCreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        long batchId;
        await using (var insert = Command(_sql.InsertBatch, connection, transaction))
        {
            Add(insert.Parameters, "name", NpgsqlDbType.Text, batch.Name);
            batchId = await ReadSingleAsync(insert, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
        }

        var members = new List<JobCreation>(batch.Members.Count);
        var planned = batch.Members.Select(static m => (Job: m, State: JobState.Enqueued, Reason: JobTransitionReason.Created, Condition: (ContinuationCondition?)null));
        if (await StoreBatchJobsAsync(connection, transaction, planned, batchId, node, members, finish: null, ct).ConfigureAwait(false) is not { } membersStored)
        {
            return null;
        }

        if (!membersStored)
        {
            return new BatchCreation(null, null, members, []);
        }

        var memberCount = members.Count(static c => c.Outcome == JobCreationOutcome.Created);
        var state = BatchRules.StateAtCreation(memberCount);
        var continuations = new List<JobCreation>(batch.Continuations.Count);
        var plannedContinuations = batch.Continuations.Select(c => BatchRules.Release(state, c.Condition) is { } reason
            ? (c.Job, State: JobState.Enqueued, Reason: reason, Condition: (ContinuationCondition?)c.Condition)
            : (c.Job, State: JobState.Awaiting, Reason: JobTransitionReason.Created, Condition: (ContinuationCondition?)c.Condition));
        var finish = BatchCommand(_sql.SetBatchMembers);
        Add(finish.Parameters, "id", NpgsqlDbType.Bigint, batchId);
        Add(finish.Parameters, "state", NpgsqlDbType.Integer, (int)state);
        Add(finish.Parameters, "member_count", NpgsqlDbType.Integer, memberCount);
        if (await StoreBatchJobsAsync(connection, transaction, plannedContinuations, batchId, node, continuations, finish, ct).ConfigureAwait(false) is not { } continuationsStored)
        {
            return null;
        }

        if (!continuationsStored)
        {
            return new BatchCreation(null, null, members, continuations);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new BatchCreation(ToBatchId(batchId), state, members, continuations);
    }

    /// <summary>
    /// Stores jobs of a batch in the caller's transaction, all in one round trip, each in the state planned for it, and
    /// adds one creation per job decided to <paramref name="creations"/>, then runs <paramref name="finish"/> in the same
    /// round trip. Returns true when every job was decided; false when a job under <see cref="DuplicatePolicy.Error"/>
    /// found its key held, its creation being the last added; null when a job lost the unique index to a create it could
    /// not see, so the batch must be created again. The caller rolls back on anything but true.
    /// </summary>
    private async Task<bool?> StoreBatchJobsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<(NewJob Job, JobState State, JobTransitionReason Reason, ContinuationCondition? Condition)> jobs,
        long batchId,
        string node,
        List<JobCreation> creations,
        NpgsqlBatchCommand? finish,
        CancellationToken ct)
    {
        var planned = jobs.ToList();
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var (job, state, reason, condition) in planned)
        {
            var command = BatchCommand(_sql.CreateStoredJob);
            // A batch's jobs continue no job: a member keeps the correlation id its client gave, as a batch continuation does.
            AddStoredJob(command.Parameters, job, state, reason, condition, job.ParentId?.Value, continues: null, batchId, node);
            batch.BatchCommands.Add(command);
        }

        if (finish is not null)
        {
            batch.BatchCommands.Add(finish);
        }

        if (batch.BatchCommands.Count == 0)
        {
            return true;
        }

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        foreach (var (job, state, _, _) in planned)
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            switch (ReadStoredJob(reader))
            {
                case null:
                    return null;
                case { IsCreated: true } created:
                    creations.Add(new JobCreation(ToJobId(created.Id), JobCreationOutcome.Created, state));
                    break;
                case { } holder:
                    creations.Add(new JobCreation(ToJobId(holder.Id), JobCreationOutcome.Duplicate));
                    if (job.DuplicatePolicy == DuplicatePolicy.Error)
                    {
                        return false;
                    }

                    break;
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();
        return await ChangeIndexAsync(_sql.AddIndexEntry, jobId, index, value, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();
        return await ChangeIndexAsync(_sql.RemoveIndexEntry, jobId, index, value, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Ids are ordered by their UTF-8 bytes (the "C" collation), which for ids is their ordinal order.</remarks>
    public async Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.QueryIndex);
        Add(command.Parameters, "index_name", NpgsqlDbType.Text, index);
        Add(command.Parameters, "value", NpgsqlDbType.Text, value);
        Add(command.Parameters, "after", NpgsqlDbType.Text, page.After?.Value);
        Add(command.Parameters, "size", NpgsqlDbType.Integer, page.Size);
        return await ReadAllAsync(command, static reader => new JobId(reader.GetString(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<long> CountAsync(string index, string value, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        await using var command = Command(_sql.CountIndex);
        Add(command.Parameters, "index_name", NpgsqlDbType.Text, index);
        Add(command.Parameters, "value", NpgsqlDbType.Text, value);
        return await ReadSingleAsync(command, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement, which locks the job's row before it decides, so adds to one job take turns. The tag is appended to
    /// the job's tags array and its entry inserted in the secondary index, unless the index already holds it. Another
    /// namespace's job is not held by the attempt, as an id never created.
    /// </remarks>
    public async Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentNullException.ThrowIfNull(tag);
        if (JobTags.FindProblem(tag) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid. {problem} {JobTags.Shape}", nameof(tag));
        }

        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return false;
        }

        await using var command = Command(_sql.AddJobTag);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "tag", NpgsqlDbType.Text, tag);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        if (reader.GetBoolean(0) || reader.GetBoolean(1))
        {
            return true;
        }

        throw new ArgumentException(
            $"Job {jobId} already carries {NewJob.MaxTagCount} tags, the most a job carries, so the tag was not added.", nameof(tag));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip of two statements in one transaction. The first locks the job's row while the run holds it, so
    /// appends to one job take turns; the second, which then sees what the append before it committed, stores the lines
    /// that fit and the log's size and mark. The sizes are the lines' own <see cref="JobLogLine.Size"/>. Another
    /// namespace's job is not held by the run, as an id never created.
    /// </remarks>
    public async Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobLogAppend.Validate(append, nameof(append));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return JobLogAppendOutcome.NotHeld;
        }

        var lines = append.Lines;
        var attempts = new int[lines.Count];
        var loggedAt = new DateTime[lines.Count];
        var levels = new short[lines.Count];
        var categories = new string[lines.Count];
        var messages = new string[lines.Count];
        var exceptions = new string?[lines.Count];
        var sizes = new long[lines.Count];
        var propertyCounts = new int[lines.Count];
        var propertyKeys = new List<string>();
        var propertyValues = new List<string?>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            attempts[i] = line.Attempt;
            loggedAt[i] = line.At.UtcDateTime;
            levels[i] = (short)line.Level;
            categories[i] = line.Category;
            messages[i] = line.Message;
            exceptions[i] = line.Exception;
            sizes[i] = line.Size;
            propertyCounts[i] = line.Properties.Count;
            foreach (var (key, value) in line.Properties)
            {
                propertyKeys.Add(key);
                propertyValues.Add(value);
            }
        }

        await using var batch = _dataSource.CreateBatch();
        var lockJob = BatchCommand(_sql.LockHeldJob);
        Add(lockJob.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(lockJob.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        batch.BatchCommands.Add(lockJob);

        var appendLines = BatchCommand(_sql.AppendJobLog);
        Add(appendLines.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(appendLines.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(appendLines.Parameters, "limit", NpgsqlDbType.Bigint, append.Limit);
        Add(appendLines.Parameters, "truncated", NpgsqlDbType.Boolean, append.Truncated);
        Add(appendLines.Parameters, "attempts", NpgsqlDbType.Array | NpgsqlDbType.Integer, attempts);
        Add(appendLines.Parameters, "logged_at", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, loggedAt);
        Add(appendLines.Parameters, "levels", NpgsqlDbType.Array | NpgsqlDbType.Smallint, levels);
        Add(appendLines.Parameters, "categories", NpgsqlDbType.Array | NpgsqlDbType.Text, categories);
        Add(appendLines.Parameters, "messages", NpgsqlDbType.Array | NpgsqlDbType.Text, messages);
        Add(appendLines.Parameters, "exceptions", NpgsqlDbType.Array | NpgsqlDbType.Text, exceptions);
        Add(appendLines.Parameters, "sizes", NpgsqlDbType.Array | NpgsqlDbType.Bigint, sizes);
        Add(appendLines.Parameters, "property_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer, propertyCounts);
        Add(appendLines.Parameters, "property_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, propertyKeys.ToArray());
        Add(appendLines.Parameters, "property_values", NpgsqlDbType.Array | NpgsqlDbType.Text, propertyValues.ToArray());
        batch.BatchCommands.Add(appendLines);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return JobLogAppendOutcome.NotHeld;
        }

        return reader.GetBoolean(0) ? JobLogAppendOutcome.Truncated : JobLogAppendOutcome.Appended;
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

        await using var command = Command(_sql.GetJobLog);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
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
    }

    /// <inheritdoc/>
    /// <remarks>One statement, which checks the lease and writes the progress with the database's time.</remarks>
    public async Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobProgress.Validate(fraction, message);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return false;
        }

        await using var command = Command(_sql.SetJobProgress);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "fraction", NpgsqlDbType.Double, fraction);
        Add(command.Parameters, "message", NpgsqlDbType.Text, message);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Closes the store's connections, and with them those of every store <see cref="ForNamespace"/> gave. Every call
    /// after the first does nothing, and so does every call on a store <see cref="ForNamespace"/> gave.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_owner != this || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _listener.DisposeAsync().ConfigureAwait(false);
        await _dataSource.DisposeAsync().ConfigureAwait(false);
        await _migrationDataSource.DisposeAsync().ConfigureAwait(false);
        await _listenDataSource.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (_owner != this || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The listener holds a connection of its own, which it closes as it stops.
        _listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _dataSource.Dispose();
        _migrationDataSource.Dispose();
        _listenDataSource.Dispose();
    }

    /// <summary>Waits for the migration lock, logging once when another session holds it.</summary>
    private async Task TakeMigrationLockAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var key = AdvisoryLockKey.Migration(_schema);
        await using (var attempt = Command("SELECT pg_try_advisory_lock(@key)", connection))
        {
            Add(attempt.Parameters, "key", NpgsqlDbType.Bigint, key);
            if (await ReadSingleAsync(attempt, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false))
            {
                return;
            }
        }

        PostgreSqlLog.MigrationLockWaiting(_logger, _schema);
        await using var wait = Command("SELECT pg_advisory_lock(@key)", connection);
        Add(wait.Parameters, "key", NpgsqlDbType.Bigint, key);

        // The wait has no limit of its own: it ends when the holder releases the lock or ends, or ct cancels it.
        wait.CommandTimeout = 0;
        await wait.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The stored schema version; 0 when the schema or its version table does not exist yet.</summary>
    private async Task<int> ReadStoredVersionAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, _sql.StoreStateTable, ct).ConfigureAwait(false))
        {
            return 0;
        }

        await using var command = Command(_sql.StoredVersion, connection);
        return await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
    }

    // to_regclass answers null for a missing table, so an empty database leaves no error in the server's log.
    private async Task<bool> TableExistsAsync(NpgsqlConnection connection, string table, CancellationToken ct)
    {
        await using var command = Command("SELECT to_regclass(@table) IS NOT NULL", connection);
        Add(command.Parameters, "table", NpgsqlDbType.Text, table);
        return await ReadSingleAsync(command, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false);
    }

    private async Task TakeControlsExclusiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(_sql.TakeControlsExclusive, connection, transaction);
        Add(command.Parameters, "controls_key", NpgsqlDbType.Bigint, _controlsKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets a queue's pause and limit to what <paramref name="change"/> makes of the current ones, under the controls
    /// lock. A queue that is neither paused nor limited has no row.
    /// </summary>
    private async Task<bool> ChangeQueueAsync(
        string queue, Func<QueueSettings?, (bool IsPaused, int? Limit)> change, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await TakeControlsExclusiveAsync(connection, transaction, ct).ConfigureAwait(false);

        QueueSettings? current;
        await using (var read = Command(_sql.GetQueue, connection, transaction))
        {
            Add(read.Parameters, "name", NpgsqlDbType.Text, queue);
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            current = await reader.ReadAsync(ct).ConfigureAwait(false)
                ? new QueueSettings { Name = queue, IsPaused = reader.GetBoolean(0), ConcurrencyLimit = reader.IsDBNull(1) ? null : reader.GetInt32(1) }
                : null;
        }

        var (isPaused, limit) = change(current);
        if ((current?.IsPaused ?? false) == isPaused && current?.ConcurrencyLimit == limit)
        {
            return false;
        }

        var keep = isPaused || limit is not null;
        await using (var write = Command(keep ? _sql.UpsertQueue : _sql.DeleteQueue, connection, transaction))
        {
            Add(write.Parameters, "name", NpgsqlDbType.Text, queue);
            if (keep)
            {
                Add(write.Parameters, "is_paused", NpgsqlDbType.Boolean, isPaused);
                Add(write.Parameters, "concurrency_limit", NpgsqlDbType.Integer, limit);
            }

            await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // A resume, or a limit raised or removed, may admit claims the controls refused.
        if (((current?.IsPaused ?? false) && !isPaused) || (current?.ConcurrencyLimit is { } before && (limit is null || limit > before)))
        {
            await NotifyWorkAsync(connection, transaction, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Sets a key's throttle settings to what <paramref name="change"/> makes of the current ones, under the controls
    /// lock, so every claim judges the key wholly before the change or wholly after it, and no claim records a start of
    /// a rate limit being removed. A key with nothing set has no row.
    /// </summary>
    private async Task<bool> ChangeThrottleAsync(string key, Func<ThrottleRow, ThrottleRow> change, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await TakeControlsExclusiveAsync(connection, transaction, ct).ConfigureAwait(false);

        ThrottleRow current;
        await using (var read = Command(_sql.GetThrottle, connection, transaction))
        {
            Add(read.Parameters, "key", NpgsqlDbType.Text, key);
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            current = await reader.ReadAsync(ct).ConfigureAwait(false)
                ? new ThrottleRow(reader.IsDBNull(0) ? null : reader.GetInt32(0), ReadRateLimit(reader, 1))
                : default;
        }

        var next = change(current);
        if (next == current)
        {
            return false;
        }

        var keep = next.ConcurrencyKeyMax is not null || next.RateLimit is not null;
        await using (var write = Command(keep ? _sql.UpsertThrottle : _sql.DeleteThrottle, connection, transaction))
        {
            Add(write.Parameters, "key", NpgsqlDbType.Text, key);
            if (keep)
            {
                Add(write.Parameters, "concurrency_key_max", NpgsqlDbType.Integer, next.ConcurrencyKeyMax);
                Add(write.Parameters, "rate_limit", NpgsqlDbType.Integer, next.RateLimit?.Limit);
                Add(write.Parameters, "window_ticks", NpgsqlDbType.Bigint, next.RateLimit?.Window.Ticks);
                Add(write.Parameters, "sliding", NpgsqlDbType.Boolean, next.RateLimit is { } limit ? limit.Kind == RateLimitWindow.Sliding : null);
            }

            await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (current.RateLimit is not null && next.RateLimit is null)
        {
            await using var forget = Command(_sql.DeleteThrottleStarts, connection, transaction);
            Add(forget.Parameters, "key", NpgsqlDbType.Text, key);
            await forget.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (MayAdmitMore(current, next))
        {
            await NotifyWorkAsync(connection, transaction, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Whether a change of a key's settings may admit claims they refused, as a queue limit raised or removed does: a
    /// Max raised above the one in force, or a rate limit removed or replaced by one that is not at least as tight. A
    /// removed Max admits no more, since a key without one admits one job at a time.
    /// </summary>
    private static bool MayAdmitMore(ThrottleRow before, ThrottleRow after)
    {
        var maxRaised = after.ConcurrencyKeyMax is { } max && max > (before.ConcurrencyKeyMax ?? 1);
        var rateLoosened = before.RateLimit is { } old
            && (after.RateLimit is not { } limit || limit.Limit > old.Limit || limit.Window < old.Window || limit.Kind != old.Kind);
        return maxRaised || rateLoosened;
    }

    private async Task<bool> ChangeIndexAsync(string sql, JobId jobId, string index, string value, CancellationToken ct)
    {
        await using var command = Command(sql);
        Add(command.Parameters, "index_name", NpgsqlDbType.Text, index);
        Add(command.Parameters, "value", NpgsqlDbType.Text, value);
        Add(command.Parameters, "job_id", NpgsqlDbType.Text, jobId.Value);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private static async Task<T> ReadSingleAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "A statement of the Bellhop PostgreSQL store returned no row where it always returns one; the schema may " +
                "have been changed by hand.");
        }

        return read(reader);
    }

    private static async Task<IReadOnlyList<T>> ReadAllAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    /// <summary>Reads a job from the columns <see cref="StoreSql"/> lists, starting at <paramref name="first"/>.</summary>
    private static JobInfo ReadJob(NpgsqlDataReader reader, int first) => new()
    {
        Id = ToJobId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        Queue = reader.GetString(first + 2),
        Priority = reader.GetInt32(first + 3),
        State = (JobState)reader.GetInt32(first + 4),
        Payload = reader.GetString(first + 5),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(first + 6),
        ScheduledAt = ReadTime(reader, first + 7),
        RetryAt = ReadTime(reader, first + 8),
        Attempt = reader.GetInt32(first + 9),
        MaxAttempts = reader.GetInt32(first + 10),
        RetryDelays = Array.ConvertAll(reader.GetFieldValue<long[]>(first + 11), TimeSpan.FromTicks),
        Timeout = TimeSpan.FromTicks(reader.GetInt64(first + 12)),
        LeaseOwner = ReadText(reader, first + 13),
        LeaseExpiresAt = ReadTime(reader, first + 14),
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
        Tags = reader.GetFieldValue<string[]>(first + 28) is { Length: > 0 } tags ? Array.AsReadOnly(tags) : JobTags.None,
        CorrelationId = ReadText(reader, first + 29),
        Progress = ReadProgress(reader, first + 30),
    };

    /// <summary>Reads a job's progress from its four columns, starting at <paramref name="first"/>; null when none was reported.</summary>
    private static JobProgress? ReadProgress(NpgsqlDataReader reader, int first) => reader.IsDBNull(first)
        ? null
        : new JobProgress
        {
            Fraction = reader.GetDouble(first),
            Message = ReadText(reader, first + 1),
            Attempt = reader.GetInt32(first + 2),
            ReportedAt = reader.GetFieldValue<DateTimeOffset>(first + 3),
        };

    /// <summary>Reads a log line from the columns <see cref="StoreSql.GetJobLog"/> selects for one.</summary>
    private static JobLogLine ReadLogLine(NpgsqlDataReader reader)
    {
        var keys = reader.GetFieldValue<string[]>(7);
        var values = reader.GetFieldValue<string?[]>(8);
        var properties = new KeyValuePair<string, string?>[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            properties[i] = new(keys[i], values[i]);
        }

        return new JobLogLine
        {
            Attempt = reader.GetInt32(2),
            At = reader.GetFieldValue<DateTimeOffset>(3),
            Level = (LogLevel)reader.GetInt16(4),
            Category = reader.GetString(5),
            Message = reader.GetString(6),
            Properties = properties,
            Exception = ReadText(reader, 9),
        };
    }

    /// <summary>Reads a batch from the columns <see cref="StoreSql"/> lists for one, starting at <paramref name="first"/>.</summary>
    private static BatchInfo ReadBatch(NpgsqlDataReader reader, int first) => new()
    {
        Id = ToBatchId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        State = (BatchState)reader.GetInt32(first + 2),
        MemberCount = reader.GetInt32(first + 3),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(first + 4),
    };

    /// <summary>Reads a job's summary from the columns <see cref="StoreSql.QueryJobs"/> selects.</summary>
    private static JobSummary ReadSummary(NpgsqlDataReader reader) => new()
    {
        Id = ToJobId(reader.GetInt64(0)),
        Name = reader.GetString(1),
        Queue = reader.GetString(2),
        Priority = reader.GetInt32(3),
        State = (JobState)reader.GetInt32(4),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(5),
        ScheduledAt = ReadTime(reader, 6),
        RetryAt = ReadTime(reader, 7),
        Attempt = reader.GetInt32(8),
        MaxAttempts = reader.GetInt32(9),
        ParentId = ReadText(reader, 10) is { } parentId ? new JobId(parentId) : null,
        Progress = ReadProgress(reader, 11),
    };

    private static JobTransition ReadTransition(NpgsqlDataReader reader) => new()
    {
        From = reader.IsDBNull(0) ? null : (JobState)reader.GetInt32(0),
        To = (JobState)reader.GetInt32(1),
        At = reader.GetFieldValue<DateTimeOffset>(2),
        Node = reader.GetString(3),
        Reason = (JobTransitionReason)reader.GetInt32(4),
        Failure = ReadText(reader, 5) is { } exceptionType
            ? new JobFailure(exceptionType, ReadText(reader, 6) ?? string.Empty, ReadText(reader, 7) ?? string.Empty)
            : null,
        Detachment = reader.IsDBNull(8) ? null : (AttemptDetachment)reader.GetInt32(8),
    };

    private static RecurringJobRecord ReadRecurringJob(NpgsqlDataReader reader) => new()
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
        NextRunAt = ReadTime(reader, 14),
        MaxQueuedOccurrences = reader.GetInt32(15),
        MaxRunAllOccurrences = reader.GetInt32(16),
        ActiveFrom = ReadTime(reader, 17),
        ActiveUntil = ReadTime(reader, 18),
        Version = reader.GetInt64(19),
    };

    private static void AddRecurringJob(NpgsqlParameterCollection parameters, RecurringJobRecord job)
    {
        Add(parameters, "name", NpgsqlDbType.Text, job.Name);
        Add(parameters, "origin", NpgsqlDbType.Integer, (int)job.Origin);
        Add(parameters, "state", NpgsqlDbType.Integer, (int)job.State);
        Add(parameters, "state_before_orphan", NpgsqlDbType.Integer, (int?)job.StateBeforeOrphan);
        Add(parameters, "job_name", NpgsqlDbType.Text, job.JobName);
        Add(parameters, "schedule", NpgsqlDbType.Text, job.Schedule);
        Add(parameters, "time_mode", NpgsqlDbType.Integer, (int)job.TimeMode);
        Add(parameters, "time_zone", NpgsqlDbType.Text, job.TimeZone);
        Add(parameters, "misfire_policy", NpgsqlDbType.Integer, (int)job.MisfirePolicy);
        Add(parameters, "overlap_policy", NpgsqlDbType.Integer, (int)job.OverlapPolicy);
        Add(parameters, "orphan_policy", NpgsqlDbType.Integer, (int)job.OrphanPolicy);
        Add(parameters, "allow_runtime_override", NpgsqlDbType.Boolean, job.AllowRuntimeOverride);
        Add(parameters, "payload", NpgsqlDbType.Text, job.Payload);
        Add(parameters, "definition_hash", NpgsqlDbType.Text, job.DefinitionHash);
        Add(parameters, "next_run_at", NpgsqlDbType.TimestampTz, job.NextRunAt?.ToUniversalTime());
        Add(parameters, "max_queued_occurrences", NpgsqlDbType.Integer, job.MaxQueuedOccurrences);
        Add(parameters, "max_run_all_occurrences", NpgsqlDbType.Integer, job.MaxRunAllOccurrences);
        Add(parameters, "active_from", NpgsqlDbType.TimestampTz, job.ActiveFrom?.ToUniversalTime());
        Add(parameters, "active_until", NpgsqlDbType.TimestampTz, job.ActiveUntil?.ToUniversalTime());
    }

    private static void Add(NpgsqlParameterCollection parameters, string name, NpgsqlDbType type, object? value) =>
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });

    // Every command the store runs is made by one of the three methods below, which give it the store's namespace as
    // @namespace, so no statement can run without it. A statement that does not name it ignores it.

    /// <summary>A command on a connection of its own from the store's pool, with the store's namespace.</summary>
    private NpgsqlCommand Command(string sql)
    {
        var command = _dataSource.CreateCommand(sql);
        AddNamespace(command.Parameters);
        return command;
    }

    /// <summary>A command on the caller's connection and transaction, with the store's namespace.</summary>
    private NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction = null)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        AddNamespace(command.Parameters);
        return command;
    }

    /// <summary>A statement of a batch, with the store's namespace.</summary>
    private NpgsqlBatchCommand BatchCommand(string sql)
    {
        var command = new NpgsqlBatchCommand(sql);
        AddNamespace(command.Parameters);
        return command;
    }

    private void AddNamespace(NpgsqlParameterCollection parameters) => Add(parameters, "namespace", NpgsqlDbType.Text, _namespace);

    /// <summary>The channel a statement that makes work available notifies: the schema's name.</summary>
    private void AddChannel(NpgsqlParameterCollection parameters) => Add(parameters, "channel", NpgsqlDbType.Text, _schema);

    /// <summary>Notifies the schema's channel when the caller's transaction commits.</summary>
    private async Task NotifyWorkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(_sql.NotifyWork, connection, transaction);
        AddChannel(command.Parameters);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The transaction's connection, once it is known to be open and the transaction not completed.</summary>
    /// <exception cref="ArgumentException">The transaction has completed, or its connection is not open.</exception>
    private static NpgsqlConnection OpenConnectionOf(NpgsqlTransaction transaction)
    {
        const string Completed = "The transaction has completed: it was committed, rolled back or disposed, so the job " +
            "cannot be created in it, and nothing was written. Create the job in a transaction that is still open.";
        NpgsqlConnection? connection;
        try
        {
            // Npgsql keeps the connection of a committed or rolled-back transaction; only its IsolationLevel tells, by
            // throwing, as it does once the transaction is disposed.
            _ = transaction.IsolationLevel;
            connection = transaction.Connection;
        }
        catch (InvalidOperationException exception)
        {
            throw new ArgumentException(Completed, nameof(transaction), exception);
        }

        if (connection is null)
        {
            throw new ArgumentException(Completed, nameof(transaction));
        }

        if (connection.State != ConnectionState.Open)
        {
            throw new ArgumentException(
                $"The transaction's connection is {connection.State}, not open, so the job cannot be created in it, and " +
                "nothing was written.",
                nameof(transaction));
        }

        return connection;
    }

    /// <summary>
    /// Refuses a transaction whose connection is to a database other than the store's, reading only which database each
    /// is on. The store's own is read again before a refusal, since a restart or a failover changes it.
    /// </summary>
    /// <exception cref="ArgumentException">The transaction is on another database.</exception>
    private async Task RequireStoreDatabaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        DatabaseIdentity theirs;
        await using (var command = Command(StoreSql.ReadDatabaseIdentity, connection, transaction))
        {
            theirs = await ReadSingleAsync(command, DatabaseIdentity.Read, ct).ConfigureAwait(false);
        }

        var ours = _databaseIdentity;
        if (ours is null || ours != theirs)
        {
            await using var command = Command(StoreSql.ReadDatabaseIdentity);
            ours = await ReadSingleAsync(command, DatabaseIdentity.Read, ct).ConfigureAwait(false);
            _databaseIdentity = ours;
        }

        if (ours != theirs)
        {
            throw new ArgumentException(
                "The transaction is on a connection to a different database than the PostgreSQL store's, so a job created in " +
                "it would never reach the store's workers, and nothing was written. Create the job in a transaction on the " +
                "store's own database, or leave the transaction out.",
                nameof(transaction));
        }
    }

    private static bool IsUniqueKeyViolation(PostgresException exception) =>
        exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == UniqueKeyIndex;

    private static bool IsLostKeyRace(PostgresException exception) =>
        IsUniqueKeyViolation(exception) || exception.SqlState == PostgresErrorCodes.DeadlockDetected;

    private static InvalidOperationException KeyKeptChanging() =>
        new("The PostgreSQL store could not decide on a unique key: the job holding it changed on every attempt. Nothing " +
            "was stored or changed by this call; try it again.");

    private static string? ReadText(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? ReadTime(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    /// <summary>Reads an API key from the columns <see cref="StoreSql"/> lists for one.</summary>
    private static ApiKeyInfo ReadApiKey(NpgsqlDataReader reader) => new()
    {
        Name = reader.GetString(0),
        Scope = (ApiKeyScope)reader.GetInt32(1),
        KeyHash = reader.GetString(2),
        CreatedBy = reader.GetString(3),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(4),
        ExpiresAt = ReadTime(reader, 5),
        State = (ApiKeyState)reader.GetInt32(6),
        Dashboard = reader.GetString(7),
    };

    /// <summary>Reads a node's record from the columns <see cref="StoreSql.GetNodes"/> lists.</summary>
    private static NodeRecord ReadNode(NpgsqlDataReader reader)
    {
        var recurring = ReadStringMap(reader.GetString(2));
        return new NodeRecord
        {
            Node = reader.GetString(0),
            Names = reader.GetFieldValue<string[]>(1).ToFrozenSet(StringComparer.Ordinal),
            RecurringJobs = recurring.Count == 0 ? ReadOnlyDictionary<string, string>.Empty : recurring,
            LastHeartbeatAt = reader.GetFieldValue<DateTimeOffset>(3),
            Namespace = ReadText(reader, 4),
            StoppedAt = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
        };
    }

    /// <summary>Reads a node sample from the columns <see cref="StoreSql"/> lists for one.</summary>
    private static NodeSample ReadNodeSample(NpgsqlDataReader reader) => new()
    {
        Node = reader.GetString(0),
        TakenAt = reader.GetFieldValue<DateTimeOffset>(1),
        Cpu = reader.GetDouble(2),
        WorkingSet = reader.GetInt64(3),
        GcHeap = reader.GetInt64(4),
        ThreadPoolQueue = reader.GetInt64(5),
        InFlight = reader.GetInt32(6),
        Concurrency = reader.IsDBNull(7) ? null : reader.GetInt32(7),
        WorkerUtilisation = reader.IsDBNull(8) ? null : reader.GetDouble(8),
    };

    /// <summary>Reads a launch from the columns <see cref="StoreSql"/> lists for one.</summary>
    private static LaunchInfo ReadLaunch(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Kind = (LaunchKind)reader.GetInt32(1),
        JobName = reader.GetString(2),
        JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
        RecurringJobName = reader.IsDBNull(4) ? null : reader.GetString(4),
        LaunchedBy = reader.GetString(5),
        LaunchedAt = reader.GetFieldValue<DateTimeOffset>(6),
    };

    private static IReadOnlyDictionary<string, string> ReadParameters(string json)
    {
        var parameters = ReadStringMap(json);
        return parameters.Count == 0 ? JobParameters.None : parameters;
    }

    /// <summary>Reads a JSON object whose values are strings, as the store writes them with jsonb_object.</summary>
    private static FrozenDictionary<string, string> ReadStringMap(string json)
    {
        using var document = JsonDocument.Parse(json);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            map[property.Name] = property.Value.GetString()!;
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>The parameters as keys and values in matching order, after the checks every store makes; nulls for none.</summary>
    private static (string[]? Keys, string[]? Values) SplitParameters(IReadOnlyDictionary<string, string>? parameters, string paramName)
    {
        if (parameters is null)
        {
            return (null, null);
        }

        var keys = new string[parameters.Count];
        var values = new string[parameters.Count];
        var i = 0;
        foreach (var (key, value) in parameters)
        {
            ArgumentNullException.ThrowIfNull(key, paramName);
            ArgumentNullException.ThrowIfNull(value, paramName);
            if ((JobParameters.FindKeyProblem(key) ?? JobParameters.FindValueProblem(value)) is { } problem)
            {
                throw new ArgumentException($"A parameter cannot be stored. {problem}", paramName);
            }

            keys[i] = key;
            values[i] = value;
            i++;
        }

        return (keys, values);
    }

    /// <summary>
    /// Runs a claim in one transaction: the controls lock shared, then <paramref name="limits"/>, then
    /// <paramref name="take"/>, whose one row says whether the lease fits and holds the claimed job or nulls. Also
    /// answers whether the limits statement found a job with a throttle key waiting, which only ClaimJobAsync's reports,
    /// and the outcome column that follows the job's, which only ClaimJobByIdAsync's statement has.
    /// </summary>
    private async Task<(ClaimedJob? Claimed, bool ThrottleKeysWaiting, JobClaimByIdOutcome? Outcome)> ClaimAsync(
        NpgsqlBatchCommand limits, NpgsqlBatchCommand take, string leaseParamName, TimeSpan leaseDuration, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection, transaction);

        var controls = BatchCommand(_sql.TakeControlsShared);
        Add(controls.Parameters, "controls_key", NpgsqlDbType.Bigint, _controlsKey);
        batch.BatchCommands.Add(controls);
        batch.BatchCommands.Add(limits);
        batch.BatchCommands.Add(take);

        ClaimedJob? claimed = null;
        var throttleKeysWaiting = false;
        JobClaimByIdOutcome? outcome = null;
        await using (var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            // The two lock statements' results come first; the limits statement's has a row only when it took the lock.
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && reader.FieldCount > 2)
            {
                throttleKeysWaiting = reader.GetBoolean(2);
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            if (!reader.GetBoolean(0))
            {
                throw LeasePastLatestTime(leaseParamName, leaseDuration);
            }

            if (!reader.IsDBNull(1))
            {
                claimed = new ClaimedJob(ReadJob(reader, 1), reader.GetString(21), reader.GetFieldValue<TimeSpan>(1 + StoreSql.JobColumnCount));
            }

            if (reader.FieldCount > 2 + StoreSql.JobColumnCount)
            {
                outcome = (JobClaimByIdOutcome)reader.GetInt32(2 + StoreSql.JobColumnCount);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (claimed, throttleKeysWaiting, outcome);
    }

    /// <summary>
    /// Cancels a job as <see cref="CancelJobAsync"/> does, with its awaiting continuations, on the caller's connection and
    /// transaction. The cancel and the resolution are one batch: one round trip and, outside a transaction, one implicit
    /// one.
    /// </summary>
    private async Task<JobCancellation?> CancelAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long id, string node, JobTransitionReason reason, JobState? onlyState, CancellationToken ct)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        var cancel = BatchCommand(_sql.CancelJob);
        Add(cancel.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(cancel.Parameters, "node", NpgsqlDbType.Text, node);
        Add(cancel.Parameters, "reason", NpgsqlDbType.Integer, (int)reason);
        Add(cancel.Parameters, "only_state", NpgsqlDbType.Integer, (int?)onlyState);
        batch.BatchCommands.Add(cancel);
        AddResolution(batch, [id], node);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var (job, previous, changed) = (ReadJob(reader, 1), (JobState)reader.GetInt32(1 + StoreSql.JobColumnCount), reader.GetBoolean(0));
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        return new JobCancellation(job, previous, changed, await ReadResolvedAsync(reader, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Adds to the batch of a write that finishes jobs the statements that resolve what their outcome decides: their
    /// awaiting continuations (<see cref="StoreSql.ResolveContinuations"/>), then, for members, their batches
    /// (<see cref="AddMemberBatchMoves"/>). <see cref="ReadResolvedAsync"/> reads their results.
    /// </summary>
    private void AddResolution(NpgsqlBatch batch, long[] jobIds, string node)
    {
        var resolve = BatchCommand(_sql.ResolveContinuations);
        Add(resolve.Parameters, "ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, jobIds);
        Add(resolve.Parameters, "node", NpgsqlDbType.Text, node);
        AddChannel(resolve.Parameters);
        batch.BatchCommands.Add(resolve);
        AddMemberBatchMoves(batch, jobIds, node);
    }

    /// <summary>
    /// Adds to a finishing write's batch, after its resolution, the two statements that move the batches of the members
    /// <paramref name="memberIds"/> names: <see cref="StoreSql.LockMemberBatches"/>, then <see cref="StoreSql.MoveMemberBatches"/>,
    /// whose snapshot is taken once the locks are held. For a job that is no member, each is one probe of its row.
    /// </summary>
    private void AddMemberBatchMoves(NpgsqlBatch batch, long[] memberIds, string node)
    {
        var locks = BatchCommand(_sql.LockMemberBatches);
        Add(locks.Parameters, "ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, memberIds);
        batch.BatchCommands.Add(locks);
        var move = BatchCommand(_sql.MoveMemberBatches);
        Add(move.Parameters, "ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, memberIds);
        Add(move.Parameters, "node", NpgsqlDbType.Text, node);
        AddChannel(move.Parameters);
        batch.BatchCommands.Add(move);
    }

    /// <summary>
    /// Reads the results of <see cref="StoreSql.ResolveContinuations"/> and of the two statements
    /// <see cref="AddMemberBatchMoves"/> adds after it, from the reader's current result on.
    /// </summary>
    private static async Task<ResolvedContinuations> ReadResolvedAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        var jobs = new List<JobInfo>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            jobs.Add(ReadJob(reader, 0));
        }

        // The locks' result holds only the ids of the batches locked.
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var batches = await ReadMovedBatchesAsync(reader, jobs, ct).ConfigureAwait(false);
        return jobs.Count == 0 && batches.Count == 0 ? ResolvedContinuations.None : new ResolvedContinuations(jobs, batches);
    }

    /// <summary>
    /// Reads the batches <see cref="StoreSql.MoveMemberBatches"/> or <see cref="StoreSql.MoveGivenBatches"/> moved, from the
    /// reader's current result, and adds the continuations they released to <paramref name="released"/>.
    /// </summary>
    private static async Task<IReadOnlyList<BatchInfo>> ReadMovedBatchesAsync(NpgsqlDataReader reader, List<JobInfo> released, CancellationToken ct)
    {
        var batches = new List<BatchInfo>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var batch = ReadBatch(reader, 0);
            if (batches.Count == 0 || batches[^1].Id != batch.Id)
            {
                batches.Add(batch);
            }

            if (!reader.IsDBNull(StoreSql.BatchColumnCount))
            {
                released.Add(ReadJob(reader, StoreSql.BatchColumnCount));
            }
        }

        return batches;
    }

    /// <summary>The statement that cancels the awaiting continuations of removed jobs and batches, for the removing write's transaction.</summary>
    private NpgsqlBatchCommand CancelOrphansCommand(long[] parentIds, long[] batchIds, string node)
    {
        var command = BatchCommand(_sql.CancelOrphanedContinuations);
        Add(command.Parameters, "parent_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, parentIds);
        Add(command.Parameters, "batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, batchIds);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        return command;
    }

    /// <summary>
    /// Reads the continuations <see cref="StoreSql.CancelOrphanedContinuations"/> cancelled, each with the store id of the
    /// removed job or batch whose removal reached it, from the reader's current result.
    /// </summary>
    private static async Task<IReadOnlyList<(JobInfo Job, long? RootJob, long? RootBatch)>> ReadOrphansAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        var rootJob = StoreSql.JobColumnCount + 2;
        var orphans = new List<(JobInfo, long?, long?)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            orphans.Add((
                ReadJob(reader, 0),
                reader.IsDBNull(rootJob) ? null : reader.GetInt64(rootJob),
                reader.IsDBNull(rootJob + 1) ? null : reader.GetInt64(rootJob + 1)));
        }

        return orphans;
    }

    private static ResolvedContinuations ToResolved(IEnumerable<JobInfo> jobs, IReadOnlyList<BatchInfo>? batches = null)
    {
        var list = jobs.ToList();
        return list.Count == 0 && batches is not { Count: > 0 } ? ResolvedContinuations.None : new ResolvedContinuations(list, batches);
    }

    /// <summary>
    /// Stores the chain in one transaction of its own and commits it; returns the creations, ending at a step refused
    /// under <see cref="DuplicatePolicy.Error"/> with nothing stored, or null, with nothing stored, when the holder a
    /// step continues was gone or finished once locked.
    /// </summary>
    private async Task<IReadOnlyList<JobCreation>?> TryCreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var creations = new List<JobCreation>(steps.Count);
        (long Id, JobState State)? previous = null;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var (state, reason) = previous is { } before
                ? ContinuationRules.Resolve(before.State, ContinuationCondition.OnSuccess) ?? (JobState.Awaiting, JobTransitionReason.Created)
                : (JobState.Enqueued, JobTransitionReason.Created);
            var stored = await CreateStoredJobAsync(
                connection,
                transaction,
                step,
                state,
                reason,
                previous is null ? null : ContinuationCondition.OnSuccess,
                previous is { } parent ? ToJobId(parent.Id).Value : step.ParentId?.Value,
                continues: previous?.Id,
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
                // Disposing the transaction rolls back the steps before this one.
                return creations;
            }

            if (i == steps.Count - 1)
            {
                break;
            }

            // The next step continues the holder, so it is locked and read as a continuation's parent is. A holder that
            // is an earlier step of this chain is this transaction's own row and is read as written. One that finished
            // since the step's snapshot no longer holds the key, so the chain is decided again, and that step is created.
            if (await LockContinuationParentAsync(connection, transaction, stored.Id, ct).ConfigureAwait(false) is not { } holderState ||
                JobRequeue.IsFinished(holderState))
            {
                return null;
            }

            previous = (stored.Id, holderState);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return creations;
    }

    /// <summary>
    /// Locks a job that is about to get a continuation, with its awaiting ancestors (<see cref="StoreSql.LockContinuationParent"/>),
    /// and returns its latest state; null when no job has the id.
    /// </summary>
    private async Task<JobState?> LockContinuationParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken ct)
    {
        await using var command = Command(_sql.LockContinuationParent, connection, transaction);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        var locked = await ReadAllAsync(command, static reader => (Depth: reader.GetInt32(0), State: (JobState)reader.GetInt32(1)), ct).ConfigureAwait(false);
        return locked.Count > 0 && locked[^1].Depth == 0 ? locked[^1].State : null;
    }

    /// <summary>
    /// Stores a continuation or a chain step in <paramref name="state"/>, in the caller's transaction; or, when an active
    /// job holds its unique key, stores nothing and returns that job's id. A run that loses the unique index to a create
    /// it could not see is repeated, and then finds that create's job.
    /// </summary>
    private async Task<StoredJob> CreateStoredJobAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NewJob job,
        JobState state,
        JobTransitionReason reason,
        ContinuationCondition? condition,
        string? parentId,
        long? continues,
        string node,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            await using var command = Command(_sql.CreateStoredJob, connection, transaction);
            AddStoredJob(command.Parameters, job, state, reason, condition, parentId, continues, batchId: null, node);
            var stored = await ReadSingleAsync(command, ReadStoredJob, ct).ConfigureAwait(false);
            if (stored is { } decided)
            {
                return decided;
            }
        }

        throw KeyKeptChanging();
    }

    /// <summary>The parameters of <see cref="StoreSql.CreateStoredJob"/>.</summary>
    private void AddStoredJob(
        NpgsqlParameterCollection p,
        NewJob job,
        JobState state,
        JobTransitionReason reason,
        ContinuationCondition? condition,
        string? parentId,
        long? continues,
        long? batchId,
        string node)
    {
        Add(p, "name", NpgsqlDbType.Text, job.Name);
        Add(p, "queue", NpgsqlDbType.Text, job.Queue);
        Add(p, "priority", NpgsqlDbType.Integer, job.Priority);
        Add(p, "payload", NpgsqlDbType.Text, job.Payload);
        Add(p, "max_attempts", NpgsqlDbType.Integer, job.MaxAttempts);
        Add(p, "retry_delay_ticks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, job.RetryDelays.Select(static d => d.Ticks).ToArray());
        Add(p, "timeout_ticks", NpgsqlDbType.Bigint, job.Timeout.Ticks);
        Add(p, "parent_id", NpgsqlDbType.Text, parentId);
        Add(p, "trace_parent", NpgsqlDbType.Text, job.TraceParent);
        Add(p, "trace_state", NpgsqlDbType.Text, job.TraceState);
        Add(p, "unique_key", NpgsqlDbType.Text, job.UniqueKey);
        AddThrottleKeys(p, job);
        AddLabels(p, job);
        Add(p, "continues", NpgsqlDbType.Bigint, continues);
        Add(p, "state", NpgsqlDbType.Integer, (int)state);
        Add(p, "reason", NpgsqlDbType.Integer, (int)reason);
        Add(p, "condition", NpgsqlDbType.Integer, (int?)condition);
        Add(p, "batch_id", NpgsqlDbType.Bigint, batchId);
        Add(p, "node", NpgsqlDbType.Text, node);
        AddChannel(p);
    }

    /// <summary>
    /// Reads the row of <see cref="StoreSql.CreateStoredJob"/>: the job created, or the holder of its key; null when the
    /// statement lost the unique index to a create it could not see, and must run again.
    /// </summary>
    private static StoredJob? ReadStoredJob(NpgsqlDataReader reader) =>
        !reader.IsDBNull(0) ? new StoredJob(reader.GetInt64(0), IsCreated: true)
        : !reader.IsDBNull(1) ? new StoredJob(reader.GetInt64(1), IsCreated: false)
        : null;

    private async Task LockOccurrencesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var command = Command(_sql.TakeOccurrencesLock, connection, transaction);
        Add(command.Parameters, "occurrences_key", NpgsqlDbType.Bigint, AdvisoryLockKey.Occurrences(_schema, name));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> RecurringJobExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var command = Command(_sql.RecurringJobExists, connection, transaction);
        Add(command.Parameters, "name", NpgsqlDbType.Text, name);
        return await ReadSingleAsync(command, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false);
    }

    /// <summary>The name's waiting occurrences, and its started ones whose job is still active, oldest first.</summary>
    private async Task<IReadOnlyList<OpenOccurrence>> ReadOpenOccurrencesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var command = Command(_sql.GetOpenOccurrences, connection, transaction);
        Add(command.Parameters, "name", NpgsqlDbType.Text, name);
        return await ReadAllAsync(
            command,
            static reader => new OpenOccurrence(
                reader.GetInt64(0),
                (RecurringOccurrenceState)reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : (JobState)reader.GetInt32(3)),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the occurrence and decides it by its overlap policy against the earlier occurrences of its name, as the
    /// in-memory store does, in the caller's transaction.
    /// </summary>
    private async Task<OccurrenceDecision> DecideAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, NewOccurrence occurrence, string node, CancellationToken ct)
    {
        var name = occurrence.RecurringJobName;
        await LockOccurrencesAsync(connection, transaction, name, ct).ConfigureAwait(false);
        var open = await ReadOpenOccurrencesAsync(connection, transaction, name, ct).ConfigureAwait(false);
        var inTheWay = open.Where(static o => o.IsInTheWay).ToList();
        if (inTheWay.Count == 0 || occurrence.OverlapPolicy is OverlapPolicy.Allow or OverlapPolicy.CancelPrevious)
        {
            var cancellations = new List<JobCancellation>();
            if (occurrence.OverlapPolicy == OverlapPolicy.CancelPrevious)
            {
                // A waiting occurrence in the way has no job to cancel.
                foreach (var previous in inTheWay.Where(static o => o.JobId is not null))
                {
                    if (await CancelAsync(connection, transaction, previous.JobId!.Value, node, JobTransitionReason.Cancelled, onlyState: null, ct)
                        .ConfigureAwait(false) is { } cancellation)
                    {
                        cancellations.Add(cancellation);
                    }
                }
            }

            var (id, scheduledFor) = await InsertOccurrenceAsync(
                connection, transaction, name, RecurringOccurrenceState.Started, skipReason: null, occurrence.ScheduledFor, job: null, ct).ConfigureAwait(false);
            var started = await StartAsync(connection, transaction, id, occurrence.Job, open, node, cancellations, ct).ConfigureAwait(false);
            return new OccurrenceDecision(Occurrence(id, name, RecurringOccurrenceState.Started, scheduledFor, started.Id, null), started, cancellations);
        }

        if (occurrence.OverlapPolicy == OverlapPolicy.Queue &&
            open.Count(static o => o.State == RecurringOccurrenceState.Waiting) < occurrence.MaxQueuedOccurrences)
        {
            var (waiting, at) = await InsertOccurrenceAsync(
                connection, transaction, name, RecurringOccurrenceState.Waiting, skipReason: null, occurrence.ScheduledFor, occurrence.Job, ct).ConfigureAwait(false);
            return new OccurrenceDecision(Occurrence(waiting, name, RecurringOccurrenceState.Waiting, at, null, null), job: null, cancellations: []);
        }

        var reason = occurrence.OverlapPolicy == OverlapPolicy.Queue ? RecurringOccurrenceSkipReason.QueueFull : RecurringOccurrenceSkipReason.Overlap;
        var (skipped, skippedFor) = await InsertOccurrenceAsync(
            connection, transaction, name, RecurringOccurrenceState.Skipped, reason, occurrence.ScheduledFor, job: null, ct).ConfigureAwait(false);
        return new OccurrenceDecision(Occurrence(skipped, name, RecurringOccurrenceState.Skipped, skippedFor, null, reason), job: null, cancellations: []);
    }

    /// <summary>
    /// Starts the name's earliest waiting occurrence when none created before it is in the way; null when it must wait
    /// on, or another node started it first.
    /// </summary>
    private async Task<OccurrenceDecision?> StartTurnAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string name, string node, CancellationToken ct)
    {
        var open = await ReadOpenOccurrencesAsync(connection, transaction, name, ct).ConfigureAwait(false);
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
        await using (var command = Command(_sql.GetWaitingOccurrenceJob, connection, transaction))
        {
            Add(command.Parameters, "occurrence_id", NpgsqlDbType.Bigint, first.Id);
            (scheduledFor, job) = await ReadSingleAsync(
                command,
                static reader => (reader.GetFieldValue<DateTimeOffset>(0), new NewJob(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    parentId: ReadText(reader, 8) is { } parent ? new JobId(parent) : null,
                    traceParent: ReadText(reader, 9),
                    traceState: ReadText(reader, 10),
                    maxAttempts: reader.GetInt32(5),
                    retryDelays: Array.ConvertAll(reader.GetFieldValue<long[]>(6), TimeSpan.FromTicks),
                    timeout: TimeSpan.FromTicks(reader.GetInt64(7)),
                    concurrencyKey: ReadText(reader, 11),
                    rateLimitKey: ReadText(reader, 12),
                    isLongRunning: reader.GetBoolean(13),
                    tags: reader.GetFieldValue<string[]>(14),
                    correlationId: ReadText(reader, 15),
                    parameters: ReadParameters(reader.GetString(16)))),
                ct).ConfigureAwait(false);
        }

        var cancellations = new List<JobCancellation>();
        var started = await StartAsync(connection, transaction, first.Id, job, earlier, node, cancellations, ct).ConfigureAwait(false);
        return new OccurrenceDecision(
            Occurrence(first.Id, name, RecurringOccurrenceState.Started, scheduledFor, started.Id, null), started, cancellations);
    }

    /// <summary>
    /// Enqueues the occurrence's job and records the occurrence started with it, then supersedes the Unroutable jobs of
    /// the occurrences created before it, in the caller's transaction.
    /// </summary>
    private async Task<JobInfo> StartAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long occurrenceId,
        NewJob job,
        IReadOnlyList<OpenOccurrence> earlier,
        string node,
        List<JobCancellation> cancellations,
        CancellationToken ct)
    {
        JobInfo started;
        await using (var command = Command(_sql.StartOccurrence, connection, transaction))
        {
            AddOccurrenceJob(command.Parameters, job);
            Add(command.Parameters, "occurrence_id", NpgsqlDbType.Bigint, occurrenceId);
            Add(command.Parameters, "node", NpgsqlDbType.Text, node);
            AddChannel(command.Parameters);
            started = await ReadSingleAsync(command, static reader => ReadJob(reader, 0), ct).ConfigureAwait(false);
        }

        // Only a job still Unroutable is superseded: one returned to Enqueued since the read is left as it is.
        foreach (var previous in earlier.Where(static o => o.JobState == JobState.Unroutable))
        {
            if (await CancelAsync(connection, transaction, previous.JobId!.Value, node, JobTransitionReason.Superseded, JobState.Unroutable, ct)
                .ConfigureAwait(false) is { Changed: true } superseded)
            {
                cancellations.Add(superseded);
            }
        }

        return started;
    }

    /// <summary>Stores an occurrence; a waiting one with the job it enqueues when it starts, a skipped one as the name's outcome.</summary>
    private async Task<(long Id, DateTimeOffset ScheduledFor)> InsertOccurrenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string name,
        RecurringOccurrenceState state,
        RecurringOccurrenceSkipReason? skipReason,
        DateTimeOffset? scheduledFor,
        NewJob? job,
        CancellationToken ct)
    {
        await using var command = Command(_sql.InsertOccurrence, connection, transaction);
        var p = command.Parameters;
        Add(p, "name", NpgsqlDbType.Text, name);
        Add(p, "state", NpgsqlDbType.Integer, (int)state);
        Add(p, "skip_reason", NpgsqlDbType.Integer, (int?)skipReason);
        Add(p, "scheduled_for", NpgsqlDbType.TimestampTz, scheduledFor);
        Add(p, "job_name", NpgsqlDbType.Text, job?.Name);
        Add(p, "payload", NpgsqlDbType.Text, job?.Payload);
        Add(p, "queue", NpgsqlDbType.Text, job?.Queue);
        Add(p, "priority", NpgsqlDbType.Integer, job?.Priority);
        Add(p, "max_attempts", NpgsqlDbType.Integer, job?.MaxAttempts);
        Add(p, "retry_delay_ticks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, job?.RetryDelays.Select(static d => d.Ticks).ToArray());
        Add(p, "timeout_ticks", NpgsqlDbType.Bigint, job?.Timeout.Ticks);
        Add(p, "parent_id", NpgsqlDbType.Text, job?.ParentId?.Value);
        Add(p, "trace_parent", NpgsqlDbType.Text, job?.TraceParent);
        Add(p, "trace_state", NpgsqlDbType.Text, job?.TraceState);
        Add(p, "concurrency_key", NpgsqlDbType.Text, job?.ConcurrencyKey);
        Add(p, "rate_limit_key", NpgsqlDbType.Text, job?.RateLimitKey);
        Add(p, "long_running", NpgsqlDbType.Boolean, job?.IsLongRunning);
        AddLabels(p, job);
        return await ReadSingleAsync(command, static reader => (reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1)), ct).ConfigureAwait(false);
    }

    /// <summary>Skips up to <paramref name="maxCount"/> of the name's waiting occurrences, oldest first, recording the last as its outcome.</summary>
    private async Task<IReadOnlyList<RecurringOccurrence>> SkipWaitingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string name, RecurringOccurrenceSkipReason reason, int maxCount, CancellationToken ct)
    {
        await using var command = Command(_sql.SkipWaitingOccurrences, connection, transaction);
        Add(command.Parameters, "name", NpgsqlDbType.Text, name);
        Add(command.Parameters, "skip_reason", NpgsqlDbType.Integer, (int)reason);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        return await ReadAllAsync(
            command,
            reader => Occurrence(reader.GetInt64(0), name, RecurringOccurrenceState.Skipped, reader.GetFieldValue<DateTimeOffset>(1), null, reason),
            ct).ConfigureAwait(false);
    }

    /// <summary>Records the instants a write missed, with the occurrences it created for them as it decided them.</summary>
    private async Task<RecurringMiss> RecordMissAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string name,
        MissedInstants missed,
        IReadOnlyList<OccurrenceDecision> decisions,
        CancellationToken ct)
    {
        var occurrences = decisions.Take(missed.CatchUpOccurrences).Select(static d => d.Occurrence).ToArray();
        await using var command = Command(_sql.InsertMiss, connection, transaction);
        var p = command.Parameters;
        Add(p, "name", NpgsqlDbType.Text, name);
        Add(p, "first_missed", NpgsqlDbType.TimestampTz, missed.First);
        Add(p, "last_missed", NpgsqlDbType.TimestampTz, missed.Last);
        Add(p, "missed_count", NpgsqlDbType.Bigint, missed.Count);
        Add(p, "dropped_count", NpgsqlDbType.Bigint, missed.Dropped);
        Add(p, "dropped_by", NpgsqlDbType.Integer, (int?)missed.DroppedBy);
        Add(p, "occurrence_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, occurrences.Select(static o => o.Id).ToArray());
        Add(p, "occurrence_states", NpgsqlDbType.Array | NpgsqlDbType.Integer, occurrences.Select(static o => (int)o.State).ToArray());
        Add(p, "occurrence_skip_reasons", NpgsqlDbType.Array | NpgsqlDbType.Integer, occurrences.Select(static o => (int?)o.SkipReason).ToArray());
        Add(p, "occurrence_scheduled_for", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, occurrences.Select(static o => o.ScheduledFor).ToArray());
        Add(p, "occurrence_job_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, occurrences.Select(static o => o.JobId is { } job && TryParseId(job, out var id) ? id : (long?)null).ToArray());
        var (missId, recordedAt) = await ReadSingleAsync(
            command, static reader => (reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1)), ct).ConfigureAwait(false);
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
            RecordedAt = recordedAt,
        };
    }

    private static RecurringMiss ReadMiss(NpgsqlDataReader reader)
    {
        var name = reader.GetString(1);
        var ids = reader.GetFieldValue<long[]>(8);
        var states = reader.GetFieldValue<int[]>(9);
        var reasons = reader.GetFieldValue<int?[]>(10);
        var times = reader.GetFieldValue<DateTimeOffset[]>(11);
        var jobs = reader.GetFieldValue<long?[]>(12);
        var occurrences = new RecurringOccurrence[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            occurrences[i] = Occurrence(
                ids[i], name, (RecurringOccurrenceState)states[i], times[i], jobs[i] is { } job ? ToJobId(job) : null,
                reasons[i] is { } reason ? (RecurringOccurrenceSkipReason)reason : null);
        }

        return new RecurringMiss
        {
            Id = reader.GetInt64(0),
            RecurringJobName = name,
            FirstMissed = reader.GetFieldValue<DateTimeOffset>(2),
            LastMissed = reader.GetFieldValue<DateTimeOffset>(3),
            MissedCount = reader.GetInt64(4),
            DroppedCount = reader.GetInt64(5),
            DroppedBy = reader.IsDBNull(6) ? null : (RecurringMissDropReason)reader.GetInt32(6),
            RecordedAt = reader.GetFieldValue<DateTimeOffset>(7),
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

    private static void AddOccurrenceJob(NpgsqlParameterCollection parameters, NewJob job)
    {
        Add(parameters, "name", NpgsqlDbType.Text, job.Name);
        Add(parameters, "queue", NpgsqlDbType.Text, job.Queue);
        Add(parameters, "priority", NpgsqlDbType.Integer, job.Priority);
        Add(parameters, "payload", NpgsqlDbType.Text, job.Payload);
        Add(parameters, "max_attempts", NpgsqlDbType.Integer, job.MaxAttempts);
        Add(parameters, "retry_delay_ticks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, job.RetryDelays.Select(static d => d.Ticks).ToArray());
        Add(parameters, "timeout_ticks", NpgsqlDbType.Bigint, job.Timeout.Ticks);
        Add(parameters, "parent_id", NpgsqlDbType.Text, job.ParentId?.Value);
        Add(parameters, "trace_parent", NpgsqlDbType.Text, job.TraceParent);
        Add(parameters, "trace_state", NpgsqlDbType.Text, job.TraceState);
        AddThrottleKeys(parameters, job);
        AddLabels(parameters, job);
    }

    private static void AddThrottleKeys(NpgsqlParameterCollection parameters, NewJob job)
    {
        Add(parameters, "concurrency_key", NpgsqlDbType.Text, job.ConcurrencyKey);
        Add(parameters, "rate_limit_key", NpgsqlDbType.Text, job.RateLimitKey);
        Add(parameters, "long_running", NpgsqlDbType.Boolean, job.IsLongRunning);
    }

    /// <summary>
    /// The job's tags, correlation id and parameters, which a create statement stores with it and indexes it under. The
    /// parameters go as keys and values in matching order, for jsonb_object, which makes an empty object of none.
    /// </summary>
    private static void AddLabels(NpgsqlParameterCollection parameters, NewJob? job)
    {
        var entries = job?.Parameters.ToArray();
        Add(parameters, "tags", NpgsqlDbType.Array | NpgsqlDbType.Text, job?.Tags.ToArray());
        Add(parameters, "correlation_id", NpgsqlDbType.Text, job?.CorrelationId);
        Add(parameters, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, entries is null ? null : Array.ConvertAll(entries, static e => e.Key));
        Add(parameters, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, entries is null ? null : Array.ConvertAll(entries, static e => e.Value));
    }

    /// <summary>
    /// Each job's items as its slice of one flat array, for a bulk statement that unnests one row per job: the slice's
    /// first and last positions, PostgreSQL arrays counting from 1 and a slice including both ends. A job with no items
    /// has a slice that ends before it starts, which PostgreSQL reads as empty.
    /// </summary>
    private static (int[] From, int[] To, T[] Items) Flatten<T>(IReadOnlyList<NewJob> jobs, Func<NewJob, IEnumerable<T>> itemsOf)
    {
        var from = new int[jobs.Count];
        var to = new int[jobs.Count];
        var items = new List<T>();
        for (var index = 0; index < jobs.Count; index++)
        {
            from[index] = items.Count + 1;
            items.AddRange(itemsOf(jobs[index]));
            to[index] = items.Count;
        }

        return (from, to, [.. items]);
    }

    /// <summary>Why a write from <paramref name="read"/> to <paramref name="replacement"/> stops the job; null when it does not.</summary>
    private static RecurringOccurrenceSkipReason? StopReason(RecurringJobRecord read, RecurringJobRecord? replacement) =>
        replacement switch
        {
            null => RecurringOccurrenceSkipReason.Removed,
            { State: RecurringJobState.Orphaned } when read.State != RecurringJobState.Orphaned => RecurringOccurrenceSkipReason.Orphaned,
            { State: RecurringJobState.Paused } when read.State == RecurringJobState.Active => RecurringOccurrenceSkipReason.Paused,
            _ => null,
        };

    private static bool TryParseId(JobId jobId, out long id)
    {
        id = 0;
        return jobId.Value.Length == IdLength
            && long.TryParse(jobId.Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    private static JobId ToJobId(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));

    /// <summary>A batch's id as this store presents it: the identity value as 19 digits, as a job's.</summary>
    private static string ToBatchId(long id) => id.ToString("D19", CultureInfo.InvariantCulture);

    private static bool TryParseBatchId(string batchId, out long id)
    {
        id = 0;
        return batchId.Length == IdLength && long.TryParse(batchId, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>The store id of a job this store read: its ids are always 19 digits.</summary>
    private static long ToId(JobId jobId) =>
        TryParseId(jobId, out var id) ? id : throw new InvalidOperationException($"The job id {jobId} is not one this store writes.");

    private static ArgumentOutOfRangeException LeasePastLatestTime(string paramName, TimeSpan duration) =>
        new(paramName, duration, "The store's time plus the lease duration is not a representable time.");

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

    /// <summary>A rate limit from its limit, window ticks and sliding columns, starting at <paramref name="first"/>; null when none is set.</summary>
    private static RateLimit? ReadRateLimit(NpgsqlDataReader reader, int first) =>
        reader.IsDBNull(first)
            ? null
            : new RateLimit(
                reader.GetInt32(first),
                TimeSpan.FromTicks(reader.GetInt64(first + 1)),
                reader.GetBoolean(first + 2) ? RateLimitWindow.Sliding : RateLimitWindow.Fixed);

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }

    /// <summary>A job a create stored, or the active job that holds its unique key.</summary>
    private readonly record struct StoredJob(long Id, bool IsCreated);

    /// <summary>A throttle key's settings as its row holds them; both null when it has no row.</summary>
    private readonly record struct ThrottleRow(int? ConcurrencyKeyMax, RateLimit? RateLimit);

    /// <summary>An occurrence that a new one of its name may find in the way or supersede, with its job's state.</summary>
    private sealed record OpenOccurrence(long Id, RecurringOccurrenceState State, long? JobId, JobState? JobState)
    {
        /// <summary>Waiting, or started with an unfinished job: an Unroutable one holds nothing back.</summary>
        public bool IsInTheWay => State == RecurringOccurrenceState.Waiting || (JobState is { } state && state != Jobs.JobState.Unroutable);
    }
}
