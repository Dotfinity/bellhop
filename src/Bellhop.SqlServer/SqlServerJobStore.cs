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
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.SqlServer;

/// <summary>
/// The job store on SQL Server, Azure SQL Database and Azure SQL Managed Instance, through plain ADO.NET
/// (Microsoft.Data.SqlClient). Every Bellhop object lives in one schema, which <see cref="MigrateAsync"/> creates and
/// upgrades with the migrations embedded in this assembly.
/// </summary>
/// <remarks>
/// <para>
/// A store works in the namespace it was created for (<see cref="BellhopOptions.Namespace"/>), which every statement
/// takes as a parameter: it sees, claims and changes only that namespace's jobs, batches, index entries, recurring
/// jobs, API keys, node samples and launches, and judges only its nodes. Another namespace's job id answers as an id
/// never created. Queues, the maintenance pause, throttles, alerts and the notification channel are the whole schema's.
/// Job ids are unique across the schema, and so are recurring job names. <see cref="ForNamespace"/> gives a store of
/// another namespace over the same connections.
/// </para>
/// <para>
/// Every decision about time (due jobs, claims, leases, live nodes) uses the database's clock, <c>SYSUTCDATETIME()</c>,
/// so nodes whose clocks drift still agree; API keys expire by the time the calling node passes, and node samples carry
/// the times their nodes took them. Times are kept in UTC
/// at datetime2(7)'s precision, 100 ns, which is one .NET tick, so a time is stored exactly.
/// </para>
/// <para>
/// Job ids are the database's identity values written as 19 digits, so their ordinal order is creation order; an id
/// in any other form names no job here. Lease tokens come from a sequence and are never issued twice.
/// </para>
/// <para>
/// Migrations hold a session-owned application lock (<c>sp_getapplock</c>) on a connection of their own that is never
/// pooled: a pooled connection would keep its session, and the lock with it, after being returned. Closing that
/// connection, whether the call succeeded, failed or was cancelled, ends the session, and SQL Server releases the lock.
/// So does a node that dies.
/// </para>
/// <para>
/// SQL Server has no LISTEN/NOTIFY, and Service Broker is not available on Azure SQL Database, so the store reports no
/// push notifications: <see cref="WaitForWorkAsync"/> ends only by its token, and nodes find new work by polling. A
/// unique key is enforced by a unique filtered index over the key of the active jobs: no write decides it from what it
/// read.
/// </para>
/// </remarks>
internal sealed class SqlServerJobStore : IJobStore, IAsyncDisposable, IDisposable
{
    // The length of OBJECT_ID's parameter: a multi-part name, quoted.
    private const int ObjectNameLength = 776;

    private const int IdLength = 19;

    // The size SqlClient gives an nvarchar(max) parameter.
    private const int MaxText = -1;

    // A batch that loses a race on the unique index to a write it could not see is run again; after this many, the key is
    // changing faster than the store can decide, and the call fails. The count is per call, so a bulk call of many
    // contended keys shares it among them.
    private const int MaxKeyAttempts = 10;

    // A transaction or a lone statement chosen as a deadlock's victim, by SQL Server or by sp_getapplock, is rolled back
    // whole, so it is run again, at most this many times in all.
    private const int MaxDeadlockAttempts = 5;

    // SQL Server's error for a deadlock's victim.
    private const int DeadlockVictim = 1205;

    private readonly string _connectionString;
    private readonly string _migrationConnectionString;
    private readonly string _schema;
    private readonly StoreSql _sql;
    private readonly SqlServerAlertsStore _alerts;
    private readonly ILogger _logger;
    private readonly string _namespace;

    // Never completes: with no notification to wait for, a wait ends only by its token.
    private readonly Task _noNotification = new TaskCompletionSource().Task;

    // The store that owns the connection pool, which only it clears on dispose; this store for that one.
    private readonly SqlServerJobStore _owner;

    // The stores of other namespaces over the owner's connections, one per namespace, shared by all of them.
    private readonly ConcurrentDictionary<string, SqlServerJobStore> _namespaces;
    private int _disposed;

    // The store's own database, read once and again after a mismatch, which a restore or a failover can cause.
    private volatile DatabaseIdentity? _databaseIdentity;

    // Set while this store's last claim found no job, so the next one first asks with one cheap read whether any waits.
    private volatile bool _idle;

    /// <summary>Creates the store for a namespace. Does no I/O: the first call connects.</summary>
    /// <param name="connectionString">The Microsoft.Data.SqlClient connection string.</param>
    /// <param name="options">The store's options.</param>
    /// <param name="loggerFactory">Creates the store's logger.</param>
    /// <param name="namespaceName">The namespace the store works in.</param>
    /// <exception cref="ArgumentException">
    /// The connection string is blank or cannot be read, or <paramref name="namespaceName"/> is not a valid namespace.
    /// </exception>
    /// <exception cref="OptionsValidationException">An option is not valid.</exception>
    public SqlServerJobStore(
        string connectionString, SqlServerStoreOptions options, ILoggerFactory loggerFactory, string namespaceName = StoreNamespace.Default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (!SchemaName.IsValid(options.Schema))
        {
            var value = options.Schema is null ? "null" : $"\"{options.Schema}\"";
            throw new OptionsValidationException(
                nameof(SqlServerStoreOptions),
                typeof(SqlServerStoreOptions),
                [
                    $"{nameof(SqlServerStoreOptions)}.{nameof(SqlServerStoreOptions.Schema)} is {value}; {SchemaName.Rule}. " +
                    $"Set it in UseSqlServer to a name such as \"{SchemaName.Default}\", or leave it unset for the default.",
                ]);
        }

        // Parsed before anything else exists, so a connection string that cannot be read fails here.
        var pooled = ReadConnectionString(connectionString);
        var unpooled = new SqlConnectionStringBuilder(pooled.ConnectionString) { Pooling = false };
        _connectionString = pooled.ConnectionString;
        _migrationConnectionString = unpooled.ConnectionString;
        _schema = options.Schema;
        _sql = new StoreSql(_schema);
        _logger = loggerFactory.CreateLogger<SqlServerJobStore>();
        _alerts = new SqlServerAlertsStore(this, _schema, _logger);
        _namespace = namespaceName;
        _owner = this;
        _namespaces = new ConcurrentDictionary<string, SqlServerJobStore>(StringComparer.Ordinal);
    }

    /// <summary>A store of another namespace that shares the owner's statements and connections.</summary>
    private SqlServerJobStore(SqlServerJobStore owner, string namespaceName)
    {
        _connectionString = owner._connectionString;
        _migrationConnectionString = owner._migrationConnectionString;
        _schema = owner._schema;
        _sql = owner._sql;
        _alerts = owner._alerts;
        _logger = owner._logger;
        _namespace = namespaceName;
        _owner = owner;
        _namespaces = owner._namespaces;
    }

    /// <summary>
    /// Reads the connection string, refusing one SqlClient cannot read with a message of the store's own. SqlClient's
    /// message quotes the keyword or value it refused, which can be a part of the password: a password holding an
    /// unquoted <c>;</c> splits the string there.
    /// </summary>
    /// <exception cref="ArgumentException">SqlClient cannot read the connection string.</exception>
    private static SqlConnectionStringBuilder ReadConnectionString(string connectionString)
    {
        try
        {
            return new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            // SqlClient's exception is left out, as its message is what would show the string.
            throw new ArgumentException(
                "The SQL Server store cannot read the connection string: SqlClient refused a keyword or a value in it. The " +
                "string is not shown, as it can hold a password; check its keywords, and quote a value that holds a ';' " +
                "or a '=' as SqlClient's documentation describes.",
                nameof(connectionString));
        }
    }

    /// <summary>
    /// The store of <paramref name="namespaceName"/> over this store's connections and schema: this store for its own
    /// namespace, and the same store on every call for another. Does no I/O. The store returned owns nothing: disposing
    /// it does nothing, and it works until the store this one was created from is disposed.
    /// </summary>
    /// <param name="namespaceName">The namespace.</param>
    /// <exception cref="ArgumentException"><paramref name="namespaceName"/> is not a valid namespace.</exception>
    internal SqlServerJobStore ForNamespace(string namespaceName)
    {
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (string.Equals(namespaceName, _namespace, StringComparison.Ordinal))
        {
            return this;
        }

        return string.Equals(namespaceName, _owner._namespace, StringComparison.Ordinal)
            ? _owner
            : _namespaces.GetOrAdd(namespaceName, static (name, owner) => new SqlServerJobStore(owner, name), _owner);
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = Command("SELECT SYSUTCDATETIME()", connection);
        return await ReadSingleAsync(command, static reader => ReadTime(reader, 0), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <see cref="StoreSchema.MigrationScript"/> names the <see cref="BellhopSchema.GetScript"/> call that gives the SQL
    /// from the stored version, for this store's schema.
    /// </remarks>
    public async Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stored = await OnConnectionAsync("schema version read", connection => ReadStoredVersionAsync(connection, ct), ct)
            .ConfigureAwait(false);

        var script = string.Create(
            CultureInfo.InvariantCulture,
            $"BellhopSchema.GetScript(\"{BellhopSchema.SqlServer}\", fromVersion: {stored}, schema: \"{_schema}\") in the Bellhop.SqlServer package");
        // The API key statements need migration 2's table, every running node writes a sample to migration 3's every
        // interval, and the launch statements need migration 4's, so this release runs on no older schema. Migration 5
        // only adds an index: on 4 retention finds the same jobs, reading more of the table.
        return new StoreSchema(stored, EmbeddedMigrations.ExpectedVersion, script, minimumVersion: 4);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The lock is a session-owned application lock whose resource is named after the schema, the one a script from
    /// <see cref="BellhopSchema.GetScript"/> also takes. Each migration runs in its own transaction with the stamp of
    /// its version, so one that is interrupted changes nothing and the next call applies it again.
    /// </remarks>
    public async Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await OpenConnectionAsync(_migrationConnectionString, ct).ConfigureAwait(false);
        await TakeMigrationLockAsync(connection, ct).ConfigureAwait(false);

        var stored = await ReadStoredVersionAsync(connection, ct).ConfigureAwait(false);
        var applied = new List<SchemaMigration>();
        foreach (var migration in EmbeddedMigrations.After(stored))
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var command = Command(migration.Render(_schema), connection, transaction))
            {
                // A migration may rewrite large tables: it runs until it ends or ct cancels it.
                command.CommandTimeout = 0;
                await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            applied.Add(new SchemaMigration(migration.Version, migration.Description));
        }

        return applied;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Transactional enqueue, through a SqlClient transaction on the store's own database; results, kept on the job's
    /// row; and namespaces, a column of each row that has one. No push notifications: SQL Server has no LISTEN/NOTIFY,
    /// so nodes poll.
    /// </remarks>
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(
            StoreCapabilities.TransactionalEnqueue | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch, in a transaction of its own, decides and writes. The unique index refuses a second active job with the
    /// key; when the batch loses to a create it could not see yet, it runs again and then finds that job as the holder.
    /// So does a batch SQL Server chose as a deadlock's victim.
    /// </remarks>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return RunCreateJobAsync(job, node, connection: null, transaction: null, ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The transaction must be a <see cref="SqlTransaction"/>. Before it writes, the store reads, in the transaction,
    /// which database its connection is on (the database's id, Service Broker identifier and creation date, from the row
    /// of sys.databases every login can read) and compares it with its own; a transaction on another database is
    /// refused, as its job would never reach this store's workers. That read touches no Bellhop table, so a refusal
    /// leaves the transaction usable.
    /// </para>
    /// <para>
    /// The job is written by the batch <see cref="CreateJobAsync"/> runs, except that an active holder of the key is read
    /// without a lock held to the end, which would otherwise keep workers from changing that job until the application
    /// commits. Under <see cref="DuplicatePolicy.ReplaceSchedule"/>, moving a scheduled holder's time does lock its row
    /// until then. The batch works within a savepoint, so losing the unique index to another create rolls back only its
    /// own writes and leaves the transaction usable; but when the application's session has <c>SET XACT_ABORT ON</c>,
    /// that error dooms the transaction, and the call fails with it.
    /// </para>
    /// <para>
    /// A call that fails for any other reason, or is cut short by its token or the command timeout, rolls back to the
    /// savepoint as well, so the transaction holds no part of the job and stays usable unless the error doomed it. Under
    /// <c>SET XACT_ABORT ON</c> SQL Server rolls back the whole transaction on such a cancel or timeout, and the
    /// application's commit then fails.
    /// </para>
    /// <para>
    /// The job's times (its creation, its due time from the delay, its enqueue and its first transition) are the
    /// batch's, not the transaction's start, so a delay is counted from the call; they can still precede the commit,
    /// which is when workers first see the job.
    /// </para>
    /// </remarks>
    public async Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(transaction);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        if (transaction is not SqlTransaction sql)
        {
            throw new ArgumentException(
                $"The transaction is a {transaction.GetType().FullName}, but the SQL Server store writes only through a " +
                $"{nameof(SqlTransaction)} on a connection to its own database, so nothing was written.",
                nameof(transaction));
        }

        var connection = OpenConnectionOf(sql);
        await RequireStoreDatabaseAsync(connection, sql, ct).ConfigureAwait(false);
        return await RunCreateJobAsync(job, node, connection, sql, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a create batch until it decides: the job created, or the holder of its key. In the application's
    /// <paramref name="transaction"/> when there is one, with <see cref="StoreSql.CreateJobInTransaction"/>; otherwise in
    /// a transaction of its own for each run, with <see cref="StoreSql.CreateJob"/>. A run that loses the unique index to
    /// a create it could not see rolls back to its savepoint and changes nothing, and the next run finds that job.
    /// </summary>
    private async Task<JobCreation> RunCreateJobAsync(
        NewJob job, string node, SqlConnection? connection, SqlTransaction? transaction, CancellationToken ct)
    {
        var parameters = JsonText.Object(job.Parameters);
        var (lostRaces, deadlocks) = (0, 0);
        while (lostRaces < MaxKeyAttempts)
        {
            (bool Fits, long? Created, long? Holder, bool Rescheduled) row;
            if (connection is not null && transaction is not null)
            {
                try
                {
                    await using var command = Command(_sql.CreateJobInTransaction, connection, transaction);
                    row = await ReadCreationAsync(command, job, node, parameters, ct).ConfigureAwait(false);
                }
                catch
                {
                    await RollBackCreateAsync(connection, transaction).ConfigureAwait(false);
                    throw;
                }
            }
            else
            {
                try
                {
                    await using var ownConnection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                    await using var own = (SqlTransaction)await ownConnection.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await using (var command = Command(_sql.CreateJob, ownConnection, own))
                    {
                        row = await ReadCreationAsync(command, job, node, parameters, ct).ConfigureAwait(false);
                    }

                    await own.CommitAsync(ct).ConfigureAwait(false);
                }
                catch (SqlException exception) when (RetriesDeadlock(exception, "job create", ref deadlocks))
                {
                    // SQL Server rolled the transaction back, so nothing was written; the next run starts over.
                    continue;
                }
            }

            // The batch decides this without raising, so an out-of-range delay leaves the application's transaction usable.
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

            lostRaces++;
        }

        throw KeyKeptChanging();
    }

    /// <summary>
    /// After a create's batch failed in the application's transaction, rolls the transaction back to the create's
    /// savepoint (<see cref="StoreSql.RollBackCreateJob"/>), so that it keeps none of the job even when SQL Server cut the
    /// batch short between its writes. Nothing is sent once the transaction or its connection has ended.
    /// </summary>
    private async Task RollBackCreateAsync(SqlConnection connection, SqlTransaction transaction)
    {
        if (transaction.Connection is null || connection.State != ConnectionState.Open)
        {
            return;
        }

        await using var command = Command(StoreSql.RollBackCreateJob, connection, transaction);

        // The call's token may be what cut the batch short, and the rollback must run all the same; the command timeout
        // bounds it.
        await command.ExecuteNonQueryOrCancelAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<(bool Fits, long? Created, long? Holder, bool Rescheduled)> ReadCreationAsync(
        SqlCommand command, NewJob job, string node, string parameters, CancellationToken ct)
    {
        var p = command.Parameters;
        AddTime(p, "scheduled_at", job.ScheduledAt);
        Add(p, "delay", SqlDbType.BigInt, job.Delay?.Ticks);
        Add(p, "name", SqlDbType.NVarChar, job.Name, NewJob.MaxNameLength);
        Add(p, "queue", SqlDbType.NVarChar, job.Queue, NewJob.MaxQueueLength);
        Add(p, "priority", SqlDbType.Int, job.Priority);
        Add(p, "payload", SqlDbType.NVarChar, job.Payload, MaxText);
        Add(p, "max_attempts", SqlDbType.Int, job.MaxAttempts);
        Add(p, "retry_delay_ticks", SqlDbType.NVarChar, JsonText.Ticks(job.RetryDelays), MaxText);
        Add(p, "timeout_ticks", SqlDbType.BigInt, job.Timeout.Ticks);
        Add(p, "parent_id", SqlDbType.NVarChar, job.ParentId?.Value, JobId.MaxLength);
        Add(p, "trace_parent", SqlDbType.NVarChar, job.TraceParent, MaxText);
        Add(p, "trace_state", SqlDbType.NVarChar, job.TraceState, NewJob.MaxTraceStateLength);
        Add(p, "unique_key", SqlDbType.NVarChar, job.UniqueKey, NewJob.MaxUniqueKeyLength);
        Add(p, "concurrency_key", SqlDbType.NVarChar, job.ConcurrencyKey, NewJob.MaxThrottleKeyLength);
        Add(p, "rate_limit_key", SqlDbType.NVarChar, job.RateLimitKey, NewJob.MaxThrottleKeyLength);
        Add(p, "long_running", SqlDbType.Bit, job.IsLongRunning);
        Add(p, "tags", SqlDbType.NVarChar, JsonText.Array(job.Tags), MaxText);
        Add(p, "correlation_id", SqlDbType.NVarChar, job.CorrelationId, NewJob.MaxCorrelationIdLength);
        Add(p, "parameters", SqlDbType.NVarChar, parameters, MaxText);
        Add(p, "replace_schedule", SqlDbType.Bit, job.DuplicatePolicy == DuplicatePolicy.ReplaceSchedule);
        Add(p, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
        return await ReadSingleAsync(
            command,
            static reader => (
                Fits: reader.GetBoolean(0),
                Created: reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1),
                Holder: reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2),
                Rescheduled: reader.GetBoolean(3)),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch, in one transaction, decides and writes the whole call, in one round trip with its commit: the jobs are
    /// one JSON parameter, an array of one object per job, which the batch reads with OPENJSON, so a call never nears SQL
    /// Server's limit on the number of parameters. An nvarchar(max) parameter holds at most 2 GB, so a call whose JSON
    /// adds up to more fails whole, storing nothing. When the batch loses to a create of a key it could not see yet, the
    /// unique index fails all of it, and it runs again in a new transaction and then finds that job as the holder; so
    /// does a batch SQL Server chose as a deadlock's victim.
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

        var json = JsonText.Write(writer => WriteJobs(writer, jobs));
        var (lostRaces, deadlocks) = (0, 0);
        while (lostRaces < MaxKeyAttempts)
        {
            IReadOnlyList<(long? Created, long? Holder, int? RefusedOrdinal, long? RefusedHolder)> rows;
            try
            {
                // The batch begins and commits its own transaction, so the call is one round trip.
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var command = Command(_sql.CreateJobs, connection);
                Add(command.Parameters, "jobs", SqlDbType.NVarChar, json, MaxText);
                Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                rows = await ReadAllAsync(
                    command,
                    static reader => (
                        reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0),
                        reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1),
                        reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2),
                        reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3)),
                    ct).ConfigureAwait(false);
            }
            catch (SqlException exception) when (IsLostKeyRace(exception))
            {
                // The key's holder committed after this batch read the holders; the next run sees the holder.
                lostRaces++;
                continue;
            }
            catch (SqlException exception) when (RetriesDeadlock(exception, "bulk job create", ref deadlocks))
            {
                // A call sharing keys was given the locks first and SQL Server rolled this one back; the next run sees the
                // holder.
                continue;
            }

            if (rows.Count != jobs.Count)
            {
                throw new InvalidOperationException(
                    $"A statement of the Bellhop SQL Server store returned {rows.Count} rows for {jobs.Count} jobs where it " +
                    "returns one per job; the schema may have been changed by hand.");
            }

            if (rows[0] is { RefusedOrdinal: { } ordinal, RefusedHolder: { } refusedHolder })
            {
                // Only a job with a unique key has a holder, so the refused job has one.
                var refused = jobs[ordinal - 1];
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
                        "A statement of the Bellhop SQL Server store neither created a job nor named the holder of its key; " +
                        "the schema may have been changed by hand."),
                };
            }

            return creations;
        }

        throw KeyKeptChanging();
    }

    /// <summary>The jobs of a bulk create as the JSON array <see cref="StoreSql.CreateJobs"/> reads, one object per job.</summary>
    private static void WriteJobs(Utf8JsonWriter writer, IReadOnlyList<NewJob> jobs)
    {
        writer.WriteStartArray();
        foreach (var job in jobs)
        {
            writer.WriteStartObject();
            writer.WriteString("name", job.Name);
            writer.WriteString("queue", job.Queue);
            writer.WriteNumber("priority", job.Priority);
            writer.WriteString("payload", job.Payload);
            writer.WriteNumber("max_attempts", job.MaxAttempts);
            writer.WritePropertyName("retry_delay_ticks");
            JsonText.WriteTicks(writer, job.RetryDelays);
            writer.WriteNumber("timeout_ticks", job.Timeout.Ticks);
            writer.WriteString("parent_id", job.ParentId?.Value);
            writer.WriteString("trace_parent", job.TraceParent);
            writer.WriteString("trace_state", job.TraceState);
            writer.WriteString("unique_key", job.UniqueKey);
            writer.WriteBoolean("rejects_duplicate", job.DuplicatePolicy == DuplicatePolicy.Error);
            writer.WriteString("concurrency_key", job.ConcurrencyKey);
            writer.WriteString("rate_limit_key", job.RateLimitKey);
            writer.WriteBoolean("long_running", job.IsLongRunning);
            writer.WritePropertyName("tags");
            JsonText.WriteArray(writer, job.Tags);
            writer.WriteString("correlation_id", job.CorrelationId);
            writer.WritePropertyName("parameters");
            JsonText.WriteObject(writer, job.Parameters);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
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

        return await OnConnectionAsync<JobInfo?>(
            "job read",
            async connection =>
            {
                await using var command = Command(_sql.GetJob, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadJob(reader, 0) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lookAhead, TimeSpan.Zero);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        return InTransactionAsync(
            "due job promotion",
            async (connection, transaction) =>
            {
                var promoted = new List<JobId>();
                TimeSpan? nextDueIn = null;
                await using (var command = Command(_sql.PromoteDueJobs, connection, transaction))
                {
                    Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                    Add(command.Parameters, "look_ahead", SqlDbType.BigInt, lookAhead.Ticks);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                    {
                        promoted.Add(ToJobId(reader.GetInt64(0)));
                    }

                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) && !reader.IsDBNull(0))
                    {
                        nextDueIn = TimeSpan.FromTicks(reader.GetInt64(0));
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new JobPromotion(promoted, nextDueIn);
            },
            ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The claim holds the controls lock shared, so a change of the maintenance pause, a queue's controls or a throttle
    /// key's settings waits for it, and, when one of its queues has a concurrency limit or a job of its names with a
    /// concurrency or rate-limit key waits in one, the limits lock, so two claims never both count the same slot, key or
    /// rate free; a job with such a key is claimed only under that lock. Claims of jobs without keys from queues without
    /// limits run side by side. The job itself is read with <c>UPDLOCK</c> and <c>READPAST</c> and claimed in the same
    /// transaction: a job another claim has locked is passed over. The locks are application locks owned by the claim's
    /// transaction, one batch with the claim.
    /// After a claim that found no job, the next one first reads, in one indexed statement, whether any job of the
    /// claim's names waits in its queues, and claims only when one does, so an idle node's poll is one light query.
    /// PostgreSQL's store also sends a claim without its throttle sets until one finds a job with a throttle key waiting;
    /// here the batch decides that itself, so every claim is one batch.
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        var queues = JsonText.Array(claim.Queues.Distinct(StringComparer.Ordinal));
        var names = JsonText.Array(claim.Names);
        if (_idle)
        {
            var waiting = await OnConnectionAsync(
                "claim probe",
                async connection =>
                {
                    await using var probe = Command(_sql.HasClaimableJob, connection);
                    Add(probe.Parameters, "queues", SqlDbType.NVarChar, queues, MaxText);
                    Add(probe.Parameters, "names", SqlDbType.NVarChar, names, MaxText);
                    return await ReadSingleAsync(probe, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
            if (!waiting)
            {
                return null;
            }
        }

        var (claimed, _) = await ClaimAsync(
            _sql.ClaimJob,
            parameters =>
            {
                Add(parameters, "queues", SqlDbType.NVarChar, queues, MaxText);
                Add(parameters, "names", SqlDbType.NVarChar, names, MaxText);
                Add(parameters, "node", SqlDbType.NVarChar, claim.Node, JobTransition.MaxNodeLength);
                Add(parameters, "lease", SqlDbType.BigInt, claim.LeaseDuration.Ticks);
                Add(parameters, "long_running_limit", SqlDbType.Int, claim.LongRunningLimit);
            },
            nameof(claim),
            claim.LeaseDuration,
            ct).ConfigureAwait(false);
        _idle = claimed is null;
        return claimed;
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

        var (fits, renewed) = await OnConnectionAsync(
            "lease renewal",
            async connection =>
            {
                await using var command = Command(_sql.RenewLease, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                Add(command.Parameters, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                Add(command.Parameters, "lease", SqlDbType.BigInt, leaseDuration.Ticks);
                return await ReadSingleAsync(
                    command,
                    static reader => (reader.GetBoolean(0), ReadOptionalTime(reader, 1)),
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return fits ? renewed : throw LeasePastLatestTime(nameof(leaseDuration), leaseDuration);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch in one transaction, one round trip with its commit: the mark, the resolution of the job's continuations,
    /// and the lock and move of its batch. For a job with no continuation the resolution is one probe of the index of
    /// awaiting continuations, and for a job that is no member the batch's steps are a probe of its row; a member of a
    /// batch with unfinished members costs a probe of the members' index more. A write SQL Server chose as a deadlock's
    /// victim was rolled back whole and runs again.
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

        return await OnConnectionAsync<StoredResult?>(
            "job result read",
            async connection =>
            {
                await using var command = Command(_sql.GetJobResult, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) || reader.IsDBNull(1))
                {
                    return null;
                }

                return reader.IsDBNull(0) ? StoredResult.Dropped(reader.GetInt64(1)) : StoredResult.Of(reader.GetString(0));
            },
            ct).ConfigureAwait(false);
    }

    private Task<ResolvedContinuations?> SucceedAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult? result, CancellationToken ct)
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

        return InTransactionAsync<ResolvedContinuations?>(
            "job success",
            async (connection, transaction) =>
            {
                ResolvedContinuations? resolved;
                await using (var command = Command(result is null ? _sql.MarkJobSucceeded : _sql.MarkJobSucceededWithResult, connection, transaction))
                {
                    var p = command.Parameters;
                    Add(p, "id", SqlDbType.BigInt, id);
                    Add(p, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                    Add(p, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    Add(p, "parameters", SqlDbType.NVarChar, parametersJson, MaxText);
                    if (result is not null)
                    {
                        Add(p, "result", SqlDbType.NVarChar, result.Json, MaxText);
                        Add(p, "result_size", SqlDbType.BigInt, result.Size);
                    }

                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    var marked = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false);
                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    var continuations = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
                    resolved = marked ? continuations : null;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return resolved;
            },
            ct);
    }

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one round trip; a retry resolves nothing.</remarks>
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

        return InTransactionAsync<ResolvedContinuations?>(
            "job failure",
            async (connection, transaction) =>
            {
                ResolvedContinuations? resolved;
                await using (var command = Command(_sql.MarkJobFailed, connection, transaction))
                {
                    var p = command.Parameters;
                    Add(p, "id", SqlDbType.BigInt, id);
                    Add(p, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                    Add(p, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    Add(p, "retry_delay", SqlDbType.BigInt, retryDelay?.Ticks);
                    Add(p, "reason", SqlDbType.Int, (int)reason);
                    Add(p, "exception_type", SqlDbType.NVarChar, failure.ExceptionType, MaxText);
                    Add(p, "message", SqlDbType.NVarChar, failure.Message, MaxText);
                    Add(p, "stack_trace", SqlDbType.NVarChar, failure.StackTrace, MaxText);
                    Add(p, "parameters", SqlDbType.NVarChar, parametersJson, MaxText);

                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    await reader.ReadOrCancelAsync(ct).ConfigureAwait(false);
                    var (fits, marked) = (reader.GetBoolean(0), !reader.IsDBNull(1));
                    if (!fits)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(retryDelay), retryDelay, "The store's time plus the retry delay is not a representable time.");
                    }

                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    var continuations = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
                    resolved = marked ? continuations : null;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return resolved;
            },
            ct);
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

        var history = await OnConnectionAsync(
            "job history read",
            async connection =>
            {
                await using var command = Command(_sql.GetJobHistory, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                return await ReadAllAsync(command, ReadTransition, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return history.Count == 0 ? null : history;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch in one transaction: the move, then the resolution of the continuations and batches of the jobs it
    /// dead-lettered or cancelled. A job whose row another session holds, such as one being claimed or finished, is
    /// passed over and left for a later call.
    /// </remarks>
    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        return InTransactionAsync(
            "lease recovery",
            async (connection, transaction) =>
            {
                var moved = new List<JobInfo>();
                ResolvedContinuations continuations;
                await using (var command = Command(_sql.RecoverExpiredLeases, connection, transaction))
                {
                    Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                    {
                        moved.Add(ReadJob(reader, 0));
                    }

                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    continuations = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new LeaseRecovery(moved, continuations);
            },
            ct);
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

        return await InTransactionAsync(
            "job release",
            async (connection, transaction) =>
            {
                int released;
                await using (var command = Command(_sql.ReleaseJob, connection, transaction))
                {
                    Add(command.Parameters, "id", SqlDbType.BigInt, id);
                    Add(command.Parameters, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    released = await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return released == 1;
            },
            ct).ConfigureAwait(false);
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

        return await InTransactionAsync(
            "job cancel",
            async (connection, transaction) =>
            {
                var cancellation = await CancelAsync(connection, transaction, id, node, JobTransitionReason.Cancelled, onlyState: null, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return cancellation;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "cancellation requests read",
            async connection =>
            {
                await using var command = Command(_sql.GetCancellationRequests, connection);
                Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>As <see cref="MarkJobSucceededAsync"/>, one round trip.</remarks>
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

        return InTransactionAsync<ResolvedContinuations?>(
            "job cancellation",
            async (connection, transaction) =>
            {
                ResolvedContinuations? resolved;
                await using (var command = Command(_sql.MarkJobCancelled, connection, transaction))
                {
                    var p = command.Parameters;
                    Add(p, "id", SqlDbType.BigInt, id);
                    Add(p, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                    Add(p, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    Add(p, "exception_type", SqlDbType.NVarChar, failure?.ExceptionType, MaxText);
                    Add(p, "message", SqlDbType.NVarChar, failure?.Message, MaxText);
                    Add(p, "stack_trace", SqlDbType.NVarChar, failure?.StackTrace, MaxText);
                    Add(p, "parameters", SqlDbType.NVarChar, parametersJson, MaxText);

                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    var marked = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false);
                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    var continuations = await ReadResolvedAsync(reader, ct).ConfigureAwait(false);
                    resolved = marked ? continuations : null;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return resolved;
            },
            ct);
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

        return await OnConnectionAsync(
            "detachment record",
            async connection =>
            {
                await using var command = Command(_sql.RecordDetachment, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                Add(command.Parameters, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                Add(command.Parameters, "detachment", SqlDbType.Int, (int)detachment);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch, in a transaction, checks the state and the key and requeues. When the unique index refuses the requeue
    /// for a holder the batch could not see yet, it runs again and then refuses the job as
    /// <see cref="JobRequeueOutcome.KeyHeld"/>; so does a batch SQL Server chose as a deadlock's victim.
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

        var (lostRaces, deadlocks) = (0, 0);
        while (lostRaces < MaxKeyAttempts)
        {
            try
            {
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                JobRequeue? requeue;
                await using (var command = Command(_sql.RequeueJob, connection, transaction))
                {
                    Add(command.Parameters, "id", SqlDbType.BigInt, id);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    Add(command.Parameters, "required_state", SqlDbType.Int, (int?)requiredState);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    requeue = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadRequeue(reader, requiredState) : null;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return requeue;
            }
            catch (SqlException exception) when (IsLostKeyRace(exception))
            {
                // The key's holder committed after this batch read the holders; the next run sees the holder.
                lostRaces++;
            }
            catch (SqlException exception) when (RetriesDeadlock(exception, "job requeue", ref deadlocks))
            {
                // SQL Server rolled the batch back as a deadlock's victim, so nothing changed; the next run starts over.
            }
        }

        throw KeyKeptChanging();
    }

    private static JobRequeue ReadRequeue(SqlDataReader reader, JobState? requiredState)
    {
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

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        // Without a tag the cursor is a bound on ids; with one, the entries are walked by their own text.
        long? afterId = query.Tag is null && page.After is { } after ? IdCursor.Above(after) : null;
        return await OnConnectionAsync(
            "dead-letter query",
            async connection =>
            {
                await using var command = Command(
                    query.Tag is null ? _sql.QueryDeadLetteredJobs(query, query.Names?.Count ?? 0, afterId is not null) : _sql.QueryDeadLetteredJobsByTag,
                    connection);
                var p = command.Parameters;
                Add(p, "after_id", SqlDbType.BigInt, afterId);
                Add(p, "after", SqlDbType.NVarChar, page.After?.Value, JobId.MaxLength);
                Add(p, "name", SqlDbType.NVarChar, query.Names?[0], NewJob.MaxNameLength);
                Add(p, "names", SqlDbType.NVarChar, query.Names is { } names ? JsonText.Array(names) : null, MaxText);
                Add(p, "queue", SqlDbType.NVarChar, query.Queue, NewJob.MaxQueueLength);
                if (query.Tag is not null)
                {
                    Add(p, "tag", SqlDbType.NVarChar, query.Tag, IJobIndex.MaxValueLength);
                }

                AddTime(p, "from", query.DeadLetteredFrom);
                AddTime(p, "before", query.DeadLetteredBefore);
                Add(p, "size", SqlDbType.Int, page.Size);
                return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch in one transaction: it locks and removes the job, then cancels the job's awaiting continuations and,
    /// for a member, locks its batch and moves it, as a member's finish does. A call that finds no job, or a processing
    /// one, rolls back and changes nothing. The job's captured log lines go with its row, by the foreign key's cascade.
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

        return await InTransactionAsync<JobDeletion?>(
            "job delete",
            async (connection, transaction) =>
            {
                JobInfo found;
                var cancelled = new List<JobInfo>();
                IReadOnlyList<BatchInfo> batches;
                await using (var command = Command(_sql.DeleteJob, connection, transaction))
                {
                    Add(command.Parameters, "id", SqlDbType.BigInt, id);
                    Add(command.Parameters, "job_id", SqlDbType.NVarChar, jobId.Value, JobId.MaxLength);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                    {
                        // Nothing of the job is stored; disposing the transaction undoes whatever the batch did.
                        return null;
                    }

                    found = ReadJob(reader, 0);
                    if (found.State == JobState.Processing)
                    {
                        // Left as it is, with its continuations: the batch cancels only those of a job no longer stored.
                        return new JobDeletion(found);
                    }

                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    cancelled.AddRange((await ReadOrphansAsync(reader, ct).ConfigureAwait(false)).Select(static o => o.Job));
                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    batches = await ReadMovedBatchesAsync(reader, cancelled, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new JobDeletion(found, ToResolved(cancelled, batches));
            },
            ct).ConfigureAwait(false);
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
        return InTransactionAsync(
            "maintenance change",
            async (connection, transaction) =>
            {
                await TakeControlsExclusiveAsync(connection, transaction, ct).ConfigureAwait(false);
                int changed;
                await using (var command = Command(_sql.SetMaintenance, connection, transaction))
                {
                    Add(command.Parameters, "maintenance_on", SqlDbType.Bit, maintenanceOn);
                    changed = await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return changed == 1;
            },
            ct);
    }

    /// <inheritdoc/>
    public async Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "processing controls read",
            async connection =>
            {
                await using var command = Command(_sql.GetProcessingControls, connection);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                await reader.ReadOrCancelAsync(ct).ConfigureAwait(false);
                var maintenanceOn = reader.GetBoolean(0);

                await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                var queues = new List<QueueSettings>();
                while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                {
                    queues.Add(new QueueSettings
                    {
                        Name = reader.GetString(0),
                        IsPaused = reader.GetBoolean(1),
                        ConcurrencyLimit = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    });
                }

                return new ProcessingControls { MaintenanceOn = maintenanceOn, Queues = queues };
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One batch in a transaction of its own, which waits while a sweep holds the nodes table.</remarks>
    public async Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();

        var names = JsonText.Array(heartbeat.Names.Order(StringComparer.Ordinal));
        var recurring = JsonText.Object(heartbeat.RecurringJobs);
        await InTransactionAsync(
            "heartbeat",
            async (connection, transaction) =>
            {
                await using (var command = Command(_sql.RecordHeartbeat, connection, transaction))
                {
                    Add(command.Parameters, "node", SqlDbType.NVarChar, heartbeat.Node, JobTransition.MaxNodeLength);
                    Add(command.Parameters, "names", SqlDbType.NVarChar, names, MaxText);
                    Add(command.Parameters, "recurring_jobs", SqlDbType.NVarChar, recurring, MaxText);
                    await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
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

        var names = JsonText.Array(heartbeat.Names);
        return await InTransactionAsync(
            "unroutable return",
            async (connection, transaction) =>
            {
                IReadOnlyList<JobId> returned;
                await using (var command = Command(_sql.ReturnUnroutableJobs, connection, transaction))
                {
                    Add(command.Parameters, "names", SqlDbType.NVarChar, names, MaxText);
                    Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, heartbeat.Node, JobTransition.MaxNodeLength);
                    returned = await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return returned;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The sweep holds the nodes table with a shared lock for its transaction, as PostgreSQL's SHARE mode does: it waits
    /// for a heartbeat being written, and a heartbeat waits for it, so the marking reads every heartbeat that came before
    /// it. Sweeps of other nodes run side by side.
    /// </remarks>
    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(unroutableAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nodeLostAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        return InTransactionAsync(
            "unroutable sweep",
            async (connection, transaction) =>
            {
                IReadOnlyList<JobInfo> marked;
                await using (var command = Command(_sql.MarkUnroutableJobs, connection, transaction))
                {
                    Add(command.Parameters, "unroutable_after", SqlDbType.BigInt, unroutableAfter.Ticks);
                    Add(command.Parameters, "node_lost_after", SqlDbType.BigInt, nodeLostAfter.Ticks);
                    Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    marked = await ReadAllAsync(command, static reader => ReadJob(reader, 0), ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return marked;
            },
            ct);
    }

    /// <inheritdoc/>
    /// <remarks>The store's namespace's nodes, and every node that records none (<see cref="NodeRecord.Namespace"/> null).</remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "nodes read",
            async connection =>
            {
                await using var command = Command(_sql.GetNodes, connection);
                return await ReadAllAsync(command, ReadNode, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement of two backward seeks of nodes_by_heartbeat.</remarks>
    public async Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "latest heartbeat read",
            async connection =>
            {
                await using var command = Command(_sql.GetLatestHeartbeat, connection);
                Add(command.Parameters, "unnamed", SqlDbType.Bit, string.Equals(_namespace, StoreNamespace.Default, StringComparison.Ordinal));
                return await ReadSingleAsync(command, static reader => ReadOptionalTime(reader, 0), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch: a loop of TOP (1) seeks over the samples' primary key, one per node and one probe for a sample in the
    /// window, stopping once the page is full, merged with the nodes whose heartbeat is in the window, read through
    /// nodes_by_heartbeat. The binary collation compares node ids ordinally, by UTF-16 code unit.
    /// </remarks>
    public async Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "seen nodes page read",
            async connection =>
            {
                await using var command = Command(_sql.GetSeenNodePage, connection);
                AddTime(command.Parameters, "heartbeat_since", heartbeatSince);
                AddTime(command.Parameters, "sample_since", sampleSince);
                Add(command.Parameters, "after", SqlDbType.NVarChar, after, JobTransition.MaxNodeLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                Add(command.Parameters, "unnamed", SqlDbType.Bit, string.Equals(_namespace, StoreNamespace.Default, StringComparison.Ordinal));
                return await ReadAllAsync(
                    command,
                    static reader => new SeenNode { Node = reader.GetString(0), Record = reader.IsDBNull(3) ? null : ReadNode(reader) },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement through the index of nodes by namespace: the store's namespace's nodes, and every node that records
    /// none. The binary collation compares node ids ordinally, by UTF-16 code unit.
    /// </remarks>
    public async Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "nodes page read",
            async connection =>
            {
                await using var command = Command(_sql.GetNodePage, connection);
                Add(command.Parameters, "after", SqlDbType.NVarChar, after, JobTransition.MaxNodeLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadNode, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (now, waitingSince) = await OnConnectionAsync(
            "scheduling lag read",
            async connection =>
            {
                await using var command = Command(_sql.GetSchedulingLag, connection);
                return await ReadSingleAsync(
                    command, static reader => (ReadTime(reader, 0), ReadOptionalTime(reader, 1)), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return waitingSince is { } since && now > since ? now - since : TimeSpan.Zero;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync<IReadOnlyList<RecurringJobRecord>>(
            "recurring jobs read",
            async connection =>
            {
                if (!await TableExistsAsync(connection, _sql.RecurringJobsTable, ct).ConfigureAwait(false))
                {
                    return [];
                }

                await using var command = Command(_sql.GetRecurringJobs, connection);
                return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobName(name);
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync<RecurringJobRecord?>(
            "recurring job read",
            async connection =>
            {
                await using var command = Command(_sql.GetRecurringJob, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, name, NewJob.MaxNameLength);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadRecurringJob(reader) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement through the index of recurring jobs by namespace and name. The binary collation compares names
    /// ordinally, by UTF-16 code unit.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobPage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "recurring jobs page read",
            async connection =>
            {
                await using var command = Command(_sql.GetRecurringJobPage, connection);
                Add(command.Parameters, "after", SqlDbType.NVarChar, after, NewJob.MaxNameLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction under the name's occurrence lock, so an occurrence left waiting by a trigger that landed after the
    /// name's removal is skipped in the same step as the add. Recurring job names are unique across the schema: a name
    /// another namespace holds is refused with an <see cref="InvalidOperationException"/>, read after the add waited for
    /// the holder's commit.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another namespace holds the recurring job's name.</exception>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        return InTransactionAsync(
            "recurring job add",
            async (connection, transaction) =>
            {
                var at = await LockOccurrencesAsync(connection, transaction, job.Name, ct).ConfigureAwait(false);
                int added;
                await using (var command = Command(_sql.AddRecurringJob, connection, transaction))
                {
                    AddRecurringJob(command.Parameters, job);
                    added = await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
                }

                if (added == 0)
                {
                    await using var holder = Command(_sql.RecurringJobNamespace, connection, transaction);
                    Add(holder.Parameters, "name", SqlDbType.NVarChar, job.Name, NewJob.MaxNameLength);
                    if (await holder.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) is string held &&
                        !string.Equals(held, _namespace, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"The recurring job \"{job.Name}\" cannot be added: recurring job names are unique across the store, and " +
                            "another application's namespace holds this one. Give the recurring job another name.");
                    }
                }

                if (added == 1)
                {
                    await SkipWaitingAsync(connection, transaction, job.Name, RecurringOccurrenceSkipReason.Removed, int.MaxValue, at, ct)
                        .ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return added == 1;
            },
            ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction under an application lock of the recurring job's name, so the decisions for one name are made one
    /// after another on every node. Only the occurrences that can be in the way are read: the waiting ones, and the
    /// started ones whose job is still active, through an index of the active jobs of occurrences.
    /// </remarks>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        return InTransactionAsync(
            "occurrence create",
            async (connection, transaction) =>
            {
                var decision = await DecideAsync(connection, transaction, occurrence, node, at: null, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return decision;
            },
            ct);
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

        var names = await OnConnectionAsync(
            "waiting occurrence names read",
            async connection =>
            {
                await using var command = Command(_sql.GetNamesWithWaitingOccurrences, connection);
                return await ReadAllAsync(command, static reader => reader.GetString(0), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        var decisions = new List<OccurrenceDecision>();
        foreach (var name in names)
        {
            if (decisions.Count == maxCount)
            {
                break;
            }

            var remaining = maxCount - decisions.Count;
            decisions.AddRange(await InTransactionAsync(
                "occurrence start",
                async (connection, transaction) =>
                {
                    var at = await LockOccurrencesAsync(connection, transaction, name, ct).ConfigureAwait(false);
                    IReadOnlyList<OccurrenceDecision> decided = [];
                    if (!await RecurringJobExistsAsync(connection, transaction, name, ct).ConfigureAwait(false))
                    {
                        var skipped = await SkipWaitingAsync(
                            connection, transaction, name, RecurringOccurrenceSkipReason.Removed, remaining, at, ct).ConfigureAwait(false);
                        decided = [.. skipped.Select(static o => new OccurrenceDecision(o, job: null, cancellations: []))];
                    }
                    else if (await StartTurnAsync(connection, transaction, name, node, at, ct).ConfigureAwait(false) is { } started)
                    {
                        decided = [started];
                    }

                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return decided;
                },
                ct).ConfigureAwait(false));
        }

        return decisions;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();
        if (recurringJobName.Length > NewJob.MaxNameLength)
        {
            // No such name is stored, and a longer parameter would be cut to the column's length.
            return [];
        }

        return await OnConnectionAsync(
            "occurrences read",
            async connection =>
            {
                await using var command = Command(_sql.GetOccurrences, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, recurringJobName, NewJob.MaxNameLength);
                return await ReadAllAsync(
                    command,
                    reader => new RecurringOccurrence
                    {
                        Id = reader.GetInt64(0),
                        RecurringJobName = recurringJobName,
                        State = (RecurringOccurrenceState)reader.GetInt32(1),
                        ScheduledFor = ReadTime(reader, 2),
                        JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
                        SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
                    },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, so one read of the occurrences, their jobs and the jobs' histories.</remarks>
    public async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        if (recurringJobName.Length > NewJob.MaxNameLength)
        {
            // No such name is stored, and a longer parameter would be cut to the column's length.
            return [];
        }

        return await OnConnectionAsync(
            "latest occurrences read",
            async connection =>
            {
                await using var command = Command(_sql.GetLatestOccurrences, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, recurringJobName, NewJob.MaxNameLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(
                    command,
                    reader => new RecurringOccurrenceRun
                    {
                        Occurrence = new RecurringOccurrence
                        {
                            Id = reader.GetInt64(0),
                            RecurringJobName = recurringJobName,
                            State = (RecurringOccurrenceState)reader.GetInt32(1),
                            ScheduledFor = ReadTime(reader, 2),
                            JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
                            SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
                        },
                        JobState = reader.IsDBNull(5) ? null : (JobState)reader.GetInt32(5),
                        AttemptStartedAt = ReadOptionalTime(reader, 6),
                        AttemptEndedAt = ReadOptionalTime(reader, 7),
                    },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch in one transaction: it finds the expired jobs, passing over rows another session holds, locks them, and
    /// removes those still expired by their latest committed versions once locked, then cancels the awaiting
    /// continuations of those removed. A job another session holds, such as one being requeued, claimed or removed by
    /// another node, or getting a continuation, is left for a later call. The jobs that finished longest ago go first,
    /// found through the index of transitions into a finished state, and are returned in ascending id order. Their
    /// captured log lines go with their rows, by the foreign key's cascade.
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

        return InTransactionAsync(
            "job retention",
            async (connection, transaction) =>
            {
                var removed = new List<JobInfo>();
                var cancelled = new List<JobInfo>();
                await using (var command = Command(_sql.RemoveExpiredJobs, connection, transaction))
                {
                    AddRetentions(command.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
                    Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                    {
                        removed.Add(ReadJob(reader, 0));
                    }

                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    cancelled.AddRange((await ReadOrphansAsync(reader, ct).ConfigureAwait(false)).Select(static o => o.Job));
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new JobRemoval(removed, ToResolved(cancelled));
            },
            ct);
    }

    private static void AddRetentions(SqlParameterCollection parameters, TimeSpan succeeded, TimeSpan cancelled, TimeSpan deadLettered)
    {
        Add(parameters, "succeeded_retention", SqlDbType.BigInt, succeeded.Ticks);
        Add(parameters, "cancelled_retention", SqlDbType.BigInt, cancelled.Ticks);
        Add(parameters, "dead_lettered_retention", SqlDbType.BigInt, deadLettered.Ticks);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();
        if (recurringJobName.Length > NewJob.MaxNameLength)
        {
            return null;
        }

        return await OnConnectionAsync<RecurringJobOutcome?>(
            "last outcome read",
            async connection =>
            {
                await using var command = Command(_sql.GetLastOutcome, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, recurringJobName, NewJob.MaxNameLength);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadOutcome(reader) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, a seek of the outcomes' primary key per name.</remarks>
    public async Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct)
    {
        var names = StorePages.ValidateRecurringJobNames(recurringJobNames, nameof(recurringJobNames));
        ct.ThrowIfCancellationRequested();
        if (names.Count == 0)
        {
            return new Dictionary<string, RecurringJobOutcome>(StringComparer.Ordinal);
        }

        var outcomes = await OnConnectionAsync(
            "last outcomes read",
            async connection =>
            {
                await using var command = Command(_sql.GetLastOutcomes, connection);
                Add(command.Parameters, "names", SqlDbType.NVarChar, JsonText.Array(names), MaxText);
                return await ReadAllAsync(command, static reader => (Name: reader.GetString(6), Outcome: ReadOutcome(reader)), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return outcomes.ToDictionary(static o => o.Name, static o => o.Outcome, StringComparer.Ordinal);
    }

    private static RecurringJobOutcome ReadOutcome(SqlDataReader reader) => new()
    {
        Kind = (RecurringJobOutcomeKind)reader.GetInt32(0),
        OccurrenceId = reader.GetInt64(1),
        ScheduledFor = ReadTime(reader, 2),
        JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
        SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
        At = ReadTime(reader, 5),
    };

    /// <inheritdoc/>
    /// <remarks>
    /// One statement, a range seek of the filtered index of the active recurring jobs by NextRunAt, decided by the
    /// database's clock.
    /// </remarks>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "due recurring jobs read",
            async connection =>
            {
                await using var command = Command(_sql.GetDueRecurringJobs, connection);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction. It takes the name's occurrence lock, and for a trigger the controls lock shared first, as a
    /// claim does, so a change of the maintenance pause waits for it. Its first write is the compare-and-set on the
    /// version read and on the database's time being earlier than <see cref="RecurringJobWrite.LandsBefore"/>, and for a
    /// trigger on maintenance being off and the NextRunAt read having come; a write that loses ends the transaction with
    /// nothing changed. The skips of a write that stops the job, the trigger's occurrences and the miss record follow in
    /// the same transaction, at the time read once the occurrence lock was taken. A write chosen as a deadlock's victim,
    /// by SQL Server or by sp_getapplock, is rolled back whole and runs again.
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
        return InTransactionAsync<RecurringJobWriteResult?>(
            "recurring job write",
            async (connection, transaction) =>
            {
                if (write.IsTrigger)
                {
                    await using var controls = Command(_sql.TakeControlsShared, connection, transaction);
                    await controls.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                var at = await LockOccurrencesAsync(connection, transaction, read.Name, ct).ConfigureAwait(false);
                RecurringJobRecord? written = null;
                await using (var command = Command(replacement is null ? _sql.RemoveRecurringJob : _sql.ReplaceRecurringJob, connection, transaction))
                {
                    if (replacement is null)
                    {
                        Add(command.Parameters, "name", SqlDbType.NVarChar, read.Name, NewJob.MaxNameLength);
                    }
                    else
                    {
                        AddRecurringJob(command.Parameters, replacement);
                        Add(command.Parameters, "is_trigger", SqlDbType.Bit, write.IsTrigger);
                        AddTime(command.Parameters, "read_next_run_at", read.NextRunAt);
                    }

                    Add(command.Parameters, "read_version", SqlDbType.BigInt, read.Version);
                    AddTime(command.Parameters, "lands_before", write.LandsBefore);
                    if (replacement is null)
                    {
                        if (await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false) != 1)
                        {
                            return null;
                        }
                    }
                    else if (await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) is long version)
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
                    await SkipWaitingAsync(connection, transaction, read.Name, reason, int.MaxValue, at, ct).ConfigureAwait(false);
                }

                var decisions = new List<OccurrenceDecision>(write.Occurrences.Count);
                foreach (var occurrence in write.Occurrences)
                {
                    decisions.Add(await DecideAsync(connection, transaction, occurrence, node, at, ct).ConfigureAwait(false));
                }

                var miss = write.Missed is { } missed
                    ? await RecordMissAsync(connection, transaction, read.Name, missed, decisions, at, ct).ConfigureAwait(false)
                    : null;
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new RecurringJobWriteResult(written, decisions, miss);
            },
            ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "recurring misses read",
            async connection =>
            {
                await using var command = Command(_sql.GetMisses, connection);
                Add(command.Parameters, "after", SqlDbType.BigInt, after);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadMiss, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>This store removes the oldest records first; a record another caller is removing is skipped, not waited for.</remarks>
    public async Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "recurring miss retention",
            async connection =>
            {
                await using var command = Command(_sql.RemoveExpiredMisses, connection);
                Add(command.Parameters, "retention", SqlDbType.BigInt, retention.Ticks);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// As <see cref="ClaimJobAsync"/>, the claim holds the controls lock shared, and the limits lock when the job's
    /// queue has a concurrency limit or the job has a concurrency or rate-limit key, so two claims never both count the
    /// same slot, key or rate free. The job is judged and claimed, its start recorded and the outcome returned in one
    /// batch. A job another session has locked, to claim, cancel, requeue or delete it, is not waited for by the claim's
    /// pick: the call claims nothing and answers <see cref="JobClaimByIdOutcome.NotEnqueued"/>.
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

        var (claimed, outcome) = await ClaimAsync(
            _sql.ClaimJobById,
            parameters =>
            {
                Add(parameters, "job_id", SqlDbType.BigInt, id);
                Add(parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                Add(parameters, "lease", SqlDbType.BigInt, leaseDuration.Ticks);
            },
            nameof(leaseDuration),
            leaseDuration,
            ct).ConfigureAwait(false);
        return claimed is null ? new JobClaimById(outcome ?? JobClaimByIdOutcome.NotEnqueued) : new JobClaimById(claimed);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var depths = await OnConnectionAsync(
            "queue depths read",
            async connection =>
            {
                await using var command = Command(_sql.GetQueueDepths, connection);
                return await ReadAllAsync(command, static reader => (Queue: reader.GetString(0), Count: reader.GetInt64(1)), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return depths.ToDictionary(depth => depth.Queue, depth => depth.Count, StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch. It walks the queues that hold an enqueued job of any namespace through the claim's index, one seek per
    /// queue, keeping the namespace's, so it reads past the queues only other namespaces use between the page's queues;
    /// each listed queue's depth counts its enqueued jobs of the namespace. Jobs another session holds at that moment are
    /// passed over, so a queue whose every enqueued job is held can be missing from one read. The binary collation
    /// compares names ordinally, by UTF-16 code unit.
    /// </remarks>
    public async Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateQueuePage(after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "queues page read",
            async connection =>
            {
                await using var command = Command(_sql.GetQueuePage, connection);
                Add(command.Parameters, "after", SqlDbType.NVarChar, after, NewJob.MaxQueueLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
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
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Ends only by <paramref name="ct"/>: SQL Server has no notification to wait for, so nodes find new work by
    /// polling.
    /// </remarks>
    public Task WaitForWorkAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _owner._disposed) != 0, this);
        return _noNotification.WaitAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        var rows = await OnConnectionAsync(
            "job counts read",
            async connection =>
            {
                await using var command = Command(_sql.GetJobCounts, connection);
                Add(command.Parameters, "window", SqlDbType.BigInt, window.Ticks);
                return await ReadAllAsync(
                    command,
                    static reader => (
                        At: ReadTime(reader, 0),
                        Succeeded: reader.GetInt64(1),
                        FailedAttempts: reader.GetInt64(2),
                        State: reader.IsDBNull(3) ? (JobState?)null : (JobState)reader.GetInt32(3),
                        Count: reader.IsDBNull(4) ? 0 : reader.GetInt64(4)),
                    ct).ConfigureAwait(false);
            },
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
    /// <remarks>
    /// Jobs whose rows another session holds at that moment, such as one being claimed, are passed over rather than
    /// waited for, so an application's open transaction never holds the read.
    /// </remarks>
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

        return await OnConnectionAsync(
            "job query",
            async connection =>
            {
                await using var command = Command(
                    byIndex ? _sql.QueryJobsByIndex : _sql.QueryJobs(query, query.Names?.Count ?? 0, afterId is not null), connection);
                var p = command.Parameters;
                if (!byIndex)
                {
                    Add(p, "after_id", SqlDbType.BigInt, afterId);
                    Add(p, "name", SqlDbType.NVarChar, query.Names?[0], NewJob.MaxNameLength);
                }
                else
                {
                    // A correlation id usually names one flow of jobs, fewer than share a tag, so its entries are the ones walked.
                    var (index, value, alsoIndex, alsoValue) = query.CorrelationId is { } correlationId
                        ? (IJobIndex.CorrelationIdIndex, correlationId, IJobIndex.TagIndex, query.Tag)
                        : (IJobIndex.TagIndex, query.Tag!, IJobIndex.CorrelationIdIndex, null);
                    Add(p, "index_name", SqlDbType.NVarChar, index, IJobIndex.MaxIndexLength);
                    Add(p, "value", SqlDbType.NVarChar, value, IJobIndex.MaxValueLength);
                    Add(p, "also_index", SqlDbType.NVarChar, alsoIndex, IJobIndex.MaxIndexLength);
                    Add(p, "also_value", SqlDbType.NVarChar, alsoValue, IJobIndex.MaxValueLength);
                    Add(p, "after", SqlDbType.NVarChar, page.After?.Value, JobId.MaxLength);
                }

                Add(p, "state", SqlDbType.Int, (int?)query.State);
                Add(p, "names", SqlDbType.NVarChar, query.Names is { } names ? JsonText.Array(names) : null, MaxText);
                Add(p, "queue", SqlDbType.NVarChar, query.Queue, NewJob.MaxQueueLength);
                Add(p, "parent_id", SqlDbType.NVarChar, query.ParentId?.Value, JobId.MaxLength);
                AddTime(p, "from", query.CreatedFrom);
                AddTime(p, "before", query.CreatedBefore);
                Add(p, "size", SqlDbType.Int, page.Size);
                return await ReadAllAsync(command, ReadSummary, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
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
    /// One transaction, on the lease row's exclusive lock. Events are found through filtered indexes and positioned by a
    /// rowversion value their inserting transaction had used, kept apart from the row's own rowversion, which moves on
    /// every update; one is read only once every transaction that could still write below it has ended, so an open
    /// transaction that wrote a job delays, and never loses, the events after it. Failure rates are counted from the
    /// store's first evaluation of a failure rate on, in whole minutes, so a window's start may be up to a minute late, a
    /// transition that commits after a later one was counted is not counted, and a job removed after its attempts were
    /// counted still counts in the window. An occurrence's start whose occurrence is no longer stored fires nothing.
    /// </remarks>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        _alerts.EvaluateRuleAsync(leaseToken, evaluation, ct);

    /// <inheritdoc/>
    public async Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await OnConnectionAsync(
            "node stop record",
            async connection =>
            {
                await using var command = Command(_sql.RecordNodeStopped, connection);
                Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement: its reads of the name and the hash hold key-range update locks until the insert, so of concurrent
    /// creates on any connections one stores its key and the others find it; a create the primary key or the unique key
    /// over the hash still turns away answers false too.
    /// </remarks>
    public async Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct)
    {
        NewApiKey.Validate(key, nameof(key));
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "API key create",
            async connection =>
            {
                await using var command = Command(_sql.CreateApiKey, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, key.Name, NewApiKey.MaxNameLength);
                Add(command.Parameters, "scope", SqlDbType.Int, (int)key.Scope);
                Add(command.Parameters, "key_hash", SqlDbType.NVarChar, key.KeyHash, NewApiKey.KeyHashLength);
                Add(command.Parameters, "created_by", SqlDbType.NVarChar, key.CreatedBy, NewApiKey.MaxCreatedByLength);
                Add(command.Parameters, "dashboard", SqlDbType.NVarChar, key.Dashboard, NewApiKey.MaxDashboardLength);
                AddTime(command.Parameters, "created_at", key.CreatedAt);
                AddTime(command.Parameters, "expires_at", key.ExpiresAt);
                return await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) is int stored ? stored == 1 : throw NoRow();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync<ApiKeyInfo?>(
            "API key read by name",
            async connection =>
            {
                await using var command = Command(_sql.FindApiKeyByName, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, name, NewApiKey.MaxNameLength);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadApiKey(reader) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        NewApiKey.RequireKeyHash(keyHash, nameof(keyHash));
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync<ApiKeyInfo?>(
            "API key read",
            async connection =>
            {
                await using var command = Command(_sql.FindApiKey, connection);
                Add(command.Parameters, "key_hash", SqlDbType.NVarChar, keyHash, NewApiKey.KeyHashLength);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadApiKey(reader) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "API keys read",
            async connection =>
            {
                await using var command = Command(_sql.GetApiKeys, connection);
                return await ReadAllAsync(command, ReadApiKey, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement through the index of keys by namespace, dashboard and name.</remarks>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateApiKeyPage(dashboard, after, maxCount);
        ct.ThrowIfCancellationRequested();
        return await OnConnectionAsync(
            "API keys page read",
            async connection =>
            {
                await using var command = Command(_sql.GetApiKeyPage, connection);
                Add(command.Parameters, "dashboard", SqlDbType.NVarChar, dashboard, NewApiKey.MaxDashboardLength);
                Add(command.Parameters, "after", SqlDbType.NVarChar, after, NewApiKey.MaxNameLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadApiKey, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One conditional update decides, so of concurrent revocations exactly one changes the key; when it changed nothing,
    /// a read in the same round trip tells a key that is not active from one that is not there.
    /// </remarks>
    public async Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "API key revoke",
            async connection =>
            {
                await using var command = Command(_sql.RevokeApiKey, connection);
                Add(command.Parameters, "name", SqlDbType.NVarChar, name, NewApiKey.MaxNameLength);
                return await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) is int outcome
                    ? (ApiKeyRevocationOutcome)outcome
                    : throw NoRow();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "API key expiry",
            async connection =>
            {
                await using var command = Command(_sql.ExpireApiKeys, connection);
                AddTime(command.Parameters, "now", now);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement: its read of the node and time holds a key-range update lock until the insert, so of writes of them
    /// on any connections one stores the sample and the others find it; one the primary key still turns away changes
    /// nothing too.
    /// </remarks>
    public async Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        NodeSample.Validate(sample, nameof(sample));
        ct.ThrowIfCancellationRequested();

        await OnConnectionAsync(
            "node sample write",
            async connection =>
            {
                await using var command = Command(_sql.WriteNodeSample, connection);
                var p = command.Parameters;
                Add(p, "node", SqlDbType.NVarChar, sample.Node, JobTransition.MaxNodeLength);
                AddTime(p, "taken_at", sample.TakenAt);
                Add(p, "cpu", SqlDbType.Float, sample.Cpu);
                Add(p, "working_set", SqlDbType.BigInt, sample.WorkingSet);
                Add(p, "gc_heap", SqlDbType.BigInt, sample.GcHeap);
                Add(p, "thread_pool_queue", SqlDbType.BigInt, sample.ThreadPoolQueue);
                Add(p, "in_flight", SqlDbType.Int, sample.InFlight);
                Add(p, "concurrency", SqlDbType.Int, sample.Concurrency);
                Add(p, "worker_utilisation", SqlDbType.Float, sample.WorkerUtilisation);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "node samples read",
            async connection =>
            {
                await using var command = Command(_sql.GetNodeSamples, connection);
                AddTime(command.Parameters, "since", since);
                return await ReadAllAsync(command, ReadNodeSample, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One statement, a range seek of the samples' primary key per node.</remarks>
    public async Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        var named = StorePages.ValidateNodes(nodes, nameof(nodes));
        ct.ThrowIfCancellationRequested();
        if (named.Count == 0)
        {
            return [];
        }

        return await OnConnectionAsync(
            "node samples of nodes read",
            async connection =>
            {
                await using var command = Command(_sql.GetSamplesOfNodes, connection);
                AddTime(command.Parameters, "since", since);
                Add(command.Parameters, "nodes", SqlDbType.NVarChar, JsonText.Array(named), MaxText);
                return await ReadAllAsync(command, ReadNodeSample, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One delete of the oldest samples it locks, passing over those a concurrent removal holds, so callers on any
    /// connections remove disjoint samples.
    /// </remarks>
    public async Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "node sample removal",
            async connection =>
            {
                await using var command = Command(_sql.RemoveNodeSamples, connection);
                AddTime(command.Parameters, "before", before);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip, its own transaction, under an application lock of the namespace's launches: the insert draws its
    /// identity under the lock, and the removal reads every record the lock made it wait for. A run chosen as a
    /// deadlock's victim changed nothing and runs again.
    /// </remarks>
    public async Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        NewLaunch.Validate(launch, nameof(launch));
        long? jobId = null;
        if (launch.JobId is { } given)
        {
            jobId = TryParseId(given, out var parsed) ? parsed : throw NewLaunch.ForeignJobId(nameof(launch));
        }

        NewLaunch.RequireKeep(keep, nameof(keep));
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "launch record",
            async connection =>
            {
                await using var command = Command(_sql.RecordLaunch, connection);
                var p = command.Parameters;
                Add(p, "resource", SqlDbType.NVarChar, AppLockResource.Launches(_schema, _namespace), AppLockResource.MaxLength);
                Add(p, "kind", SqlDbType.Int, (int)launch.Kind);
                Add(p, "job_name", SqlDbType.NVarChar, launch.JobName, NewJob.MaxNameLength);
                Add(p, "job_id", SqlDbType.BigInt, jobId);
                Add(p, "recurring_job_name", SqlDbType.NVarChar, launch.RecurringJobName, NewJob.MaxNameLength);
                Add(p, "launched_by", SqlDbType.NVarChar, launch.LaunchedBy, NewLaunch.MaxLaunchedByLength);
                AddTime(p, "launched_at", launch.LaunchedAt);
                Add(p, "keep", SqlDbType.Int, keep);
                return await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) is long id ? id : throw NoRow();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "launches read",
            async connection =>
            {
                await using var command = Command(_sql.GetLaunches, connection);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(command, ReadLaunch, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip. Tags are in the order of job_index's key: the binary collation, which compares text as if padded
    /// with spaces, then the length, so tags that differ only by trailing spaces are listed apart; a page's cursor is its
    /// last tag. A page reads each of its tags' entries and probes each entry's job, so its cost follows its tags' entries,
    /// however many jobs the store holds. Each tag's counts are read by one statement; entries and jobs another session
    /// holds at that moment are passed over.
    /// </remarks>
    public async Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        var rows = await OnConnectionAsync(
            "tag summaries read",
            async connection =>
            {
                await using var command = Command(_sql.GetTagSummaries, connection);
                Add(command.Parameters, "after", SqlDbType.NVarChar, page.After, TagSummaryPage.MaxAfterLength);
                Add(command.Parameters, "size", SqlDbType.Int, page.Size);
                return await ReadAllAsync(
                    command,
                    static reader => new TagSummary
                    {
                        Tag = reader.GetString(0),
                        Jobs = reader.GetInt64(1),
                        Succeeded = reader.GetInt64(2),
                        DeadLettered = reader.GetInt64(3),
                    },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // The batch adds the tag after the page, uncounted, when one follows. It finds the page's tags before it counts
        // them, so a tag whose last entry went in between has none: it is not listed, and the cursor still passes it.
        var found = rows.Count > page.Size ? rows.Take(page.Size).ToArray() : rows;
        return new TagSummaryList
        {
            Tags = [.. found.Where(static tag => tag.Jobs > 0)],
            Next = rows.Count > page.Size ? found[^1].Tag : null,
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement. Waiting jobs are counted among every enqueued job of the namespace; jobs another session holds at
    /// that moment are passed over.
    /// </remarks>
    public async Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        ThrottleKeyState.ValidateRead(after, maxCount);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "throttle keys read",
            async connection =>
            {
                await using var command = Command(_sql.GetThrottleKeys, connection);
                Add(command.Parameters, "after", SqlDbType.NVarChar, after, NewJob.MaxThrottleKeyLength);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                return await ReadAllAsync(
                    command,
                    static reader => new ThrottleKeyState
                    {
                        Key = reader.GetString(0),
                        ConcurrencyKeyMax = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                        RateLimit = ReadRateLimit(reader, 2),
                        Running = reader.GetInt64(5),
                        Holders = reader.IsDBNull(6) ? [] : ReadHolders(reader.GetString(6)),
                        Waiting = reader.GetInt64(7),
                        WaitingSince = ReadOptionalTime(reader, 8),
                    },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction. It first locks the parent with a shared lock held to its end, with its ancestors while they are
    /// awaiting continuations, root first: a finish, cancel, delete or removal of any of them waits for the add to
    /// commit, and the parent's state cannot change before it does. The continuation's state is then decided from the
    /// parent's locked state, and its unique key by the unique index, as <see cref="CreateJobAsync"/> decides it. An add
    /// SQL Server chose as a deadlock's victim was rolled back whole and runs again.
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

        return await InTransactionAsync<JobCreation?>(
            "continuation create",
            async (connection, transaction) =>
            {
                if (await LockContinuationParentAsync(connection, transaction, parent, ct).ConfigureAwait(false) is not { } parentState)
                {
                    // Nothing was written; disposing the transaction rolls it back.
                    return null;
                }

                var (state, reason) = ContinuationRules.Resolve(parentState, condition) ?? (JobState.Awaiting, JobTransitionReason.Created);
                var stored = await CreateStoredJobAsync(
                    connection, transaction, new StoredJobPlan(job, state, reason, condition, parentId.Value, parent), node, at: null, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored.IsCreated
                    ? new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Created, state)
                    : new JobCreation(ToJobId(stored.Id), JobCreationOutcome.Duplicate);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction, so no claimer sees the first step before the commit. A step that continues the holder of a
    /// duplicate key locks the holder as <see cref="CreateContinuationAsync"/> locks a parent, and takes its state from
    /// the holder's locked state. When that holder is gone by then, or SQL Server chooses the transaction as a deadlock's
    /// victim, as it can when another one creates the same keys in another order, the whole chain is rolled back and
    /// created again, at most a few times.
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
        var (lostRaces, deadlocks) = (0, 0);
        while (lostRaces < MaxKeyAttempts)
        {
            try
            {
                if (await TryCreateChainAsync(steps, node, ct).ConfigureAwait(false) is { } creations)
                {
                    return creations;
                }

                lostRaces++;
            }
            catch (SqlException exception) when (RetriesDeadlock(exception, "chain create", ref deadlocks))
            {
                // SQL Server rolled this chain back so that a writer waiting on its rows could go on; it runs again.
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
        return await OnConnectionAsync(
            "throttles read",
            async connection =>
            {
                await using var command = Command(_sql.GetThrottles, connection);
                return await ReadAllAsync(
                    command,
                    static reader => new ThrottleSettings
                    {
                        Key = reader.GetString(0),
                        ConcurrencyKeyMax = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                        RateLimit = ReadRateLimit(reader, 2),
                    },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction, so no claimer sees a member before the commit. The batch row is written first, then the members
    /// in one round trip, then the continuations in another, then the batch's member count and state: so five round
    /// trips with the commit, however many jobs the batch has. Each job's key is decided by the unique index against the
    /// active jobs, the batch's earlier jobs among them. When a job loses the index to a create it could not see, or SQL
    /// Server chooses the transaction as a deadlock's victim, as it can when another one creates the same keys in another
    /// order, the whole batch is rolled back and created again, at most a few times.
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
        var (lostRaces, deadlocks) = (0, 0);
        while (lostRaces < MaxKeyAttempts)
        {
            try
            {
                if (await TryCreateBatchAsync(batch, node, ct).ConfigureAwait(false) is { } creation)
                {
                    return creation;
                }

                lostRaces++;
            }
            catch (SqlException exception) when (RetriesDeadlock(exception, "batch create", ref deadlocks))
            {
                // SQL Server rolled this batch back so that a writer waiting on its rows could go on; it runs again.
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

        return await OnConnectionAsync<BatchInfo?>(
            "batch read",
            async connection =>
            {
                await using var command = Command(_sql.GetBatch, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                return await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? ReadBatch(reader, 0) : null;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// One transaction of two round trips and the commit. The first picks the batches that qualify, lowest id first, as
    /// many as fit, and locks only those and their stored members, passing over rows another session holds
    /// (<c>READPAST</c>): every other write locks a member before its batch, so removal, which locks them the other way
    /// round, never waits for either. A batch whose row or member another session holds, such as one being requeued, is
    /// left for a later call, and the batches after it are picked instead, one more round trip each time, at most a few
    /// times. SQL Server keeps a lock until the transaction ends even when a savepoint before it is rolled back to, so,
    /// unlike PostgreSQL's store, the rows a failed pick did lock stay locked until the commit; they are few and the
    /// call is brief. The second round trip locks the batches' awaiting batch continuations, then removes each batch
    /// still qualifying by what is committed once its rows are locked, with its members, and cancels the continuations
    /// of both, as <see cref="DeleteJobAsync"/> does.
    /// </para>
    /// <para>
    /// The whole call is one transaction, so its batches are removed together, however many members they have.
    /// </para>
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

        return InTransactionAsync<IReadOnlyList<BatchRemoval>>(
            "batch retention",
            async (connection, transaction) =>
            {
                var taken = await PickRemovableBatchesAsync(
                    connection, transaction, succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, ct).ConfigureAwait(false);
                if (taken.Count == 0)
                {
                    return [];
                }

                var removals = new List<(BatchInfo Batch, List<JobInfo> Members, List<JobInfo> Continuations)>();
                var byId = new Dictionary<long, int>();
                var batchOfMember = new Dictionary<long, long>();
                await using (var command = Command(_sql.RemoveBatches, connection, transaction))
                {
                    AddRetentions(command.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
                    Add(command.Parameters, "batch_ids", SqlDbType.NVarChar, JsonText.Numbers(taken.Select(static b => b.Id)), MaxText);
                    Add(command.Parameters, "member_ids", SqlDbType.NVarChar, JsonText.Numbers(taken.SelectMany(static b => b.Locked)), MaxText);
                    Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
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

                    await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
                    foreach (var (job, rootJob, rootBatch) in await ReadOrphansAsync(reader, ct).ConfigureAwait(false))
                    {
                        var root = rootBatch ?? batchOfMember[rootJob!.Value];
                        removals[byId[root]].Continuations.Add(job);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return removals.ConvertAll(r => new BatchRemoval(r.Batch, r.Members, ToResolved(r.Continuations)));
            },
            ct);
    }

    /// <summary>
    /// Picks and locks the batches retention removes next with their stored members (<see cref="StoreSql.LockRemovableBatches"/>),
    /// picking again without each batch that could not be locked whole, at most a few times; returns the batches taken
    /// whole, each with its members' ids.
    /// </summary>
    private async Task<List<(long Id, long[] Locked)>> PickRemovableBatchesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        TimeSpan succeededRetention,
        TimeSpan cancelledRetention,
        TimeSpan deadLetteredRetention,
        int maxCount,
        CancellationToken ct)
    {
        var skipped = new List<long>();
        List<(long Id, long[] Locked)> taken = [];
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            var picked = new List<(long Id, long Stored, bool BatchLocked, List<long> Locked)>();
            await using (var command = Command(_sql.LockRemovableBatches, connection, transaction))
            {
                AddRetentions(command.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
                Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
                Add(command.Parameters, "skipped", SqlDbType.NVarChar, JsonText.Numbers(skipped), MaxText);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetInt64(0);
                    if (picked.Count == 0 || picked[^1].Id != id)
                    {
                        picked.Add((id, reader.GetInt64(1), reader.GetBoolean(2), []));
                    }

                    if (!reader.IsDBNull(3))
                    {
                        picked[^1].Locked.Add(reader.GetInt64(3));
                    }
                }
            }

            // A batch whose row or a member was passed over, or with a member deleted since it was counted, cannot go whole.
            taken = [.. picked.Where(static b => b.BatchLocked && b.Locked.Count == b.Stored).Select(static b => (b.Id, b.Locked.ToArray()))];
            var blocked = picked.Where(static b => !b.BatchLocked || b.Locked.Count != b.Stored).Select(static b => b.Id).ToList();
            if (blocked.Count == 0)
            {
                break;
            }

            skipped.AddRange(blocked);
        }

        return taken;
    }

    /// <summary>
    /// Stores the batch in one transaction of its own and commits it; returns what it did, with nothing stored when a
    /// job under <see cref="DuplicatePolicy.Error"/> found its key held, or null, with nothing stored, when a job lost the
    /// unique index to a create it could not see.
    /// </summary>
    private async Task<BatchCreation?> TryCreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        long batchId;
        DateTimeOffset createdAt;
        await using (var insert = Command(_sql.InsertBatch, connection, transaction))
        {
            Add(insert.Parameters, "name", SqlDbType.NVarChar, batch.Name, BatchInfo.MaxNameLength);
            (batchId, createdAt) = await ReadSingleAsync(insert, static reader => (reader.GetInt64(0), ReadTime(reader, 1)), ct)
                .ConfigureAwait(false);
        }

        // A batch's jobs continue no job: a member keeps the correlation id its client gave, as a batch continuation does.
        var members = new List<JobCreation>(batch.Members.Count);
        var planned = batch.Members
            .Select(static m => new StoredJobPlan(m, JobState.Enqueued, JobTransitionReason.Created, null, m.ParentId?.Value, null))
            .ToList();
        if (await StoreJobsAsync(connection, transaction, planned, batchId, createdAt, node, members, ct).ConfigureAwait(false) is not { } membersStored)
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
        var plannedContinuations = batch.Continuations
            .Select(c => BatchRules.Release(state, c.Condition) is { } reason
                ? new StoredJobPlan(c.Job, JobState.Enqueued, reason, c.Condition, null, null)
                : new StoredJobPlan(c.Job, JobState.Awaiting, JobTransitionReason.Created, c.Condition, null, null))
            .ToList();
        if (await StoreJobsAsync(connection, transaction, plannedContinuations, batchId, createdAt, node, continuations, ct).ConfigureAwait(false) is not { } continuationsStored)
        {
            return null;
        }

        if (!continuationsStored)
        {
            return new BatchCreation(null, null, members, continuations);
        }

        await using (var finish = Command(_sql.SetBatchMembers, connection, transaction))
        {
            Add(finish.Parameters, "id", SqlDbType.BigInt, batchId);
            Add(finish.Parameters, "state", SqlDbType.Int, (int)state);
            Add(finish.Parameters, "member_count", SqlDbType.Int, memberCount);
            await finish.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new BatchCreation(ToBatchId(batchId), state, members, continuations);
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
    /// <remarks>Ids are ordered by the binary collation, which for ids is their ordinal order.</remarks>
    public async Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "index query",
            async connection =>
            {
                await using var command = Command(_sql.QueryIndex, connection);
                Add(command.Parameters, "index_name", SqlDbType.NVarChar, index, IJobIndex.MaxIndexLength);
                Add(command.Parameters, "value", SqlDbType.NVarChar, value, IJobIndex.MaxValueLength);
                Add(command.Parameters, "after", SqlDbType.NVarChar, page.After?.Value, JobId.MaxLength);
                Add(command.Parameters, "size", SqlDbType.Int, page.Size);
                return await ReadAllAsync(command, static reader => new JobId(reader.GetString(0)), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<long> CountAsync(string index, string value, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        return await OnConnectionAsync(
            "index count",
            async connection =>
            {
                await using var command = Command(_sql.CountIndex, connection);
                Add(command.Parameters, "index_name", SqlDbType.NVarChar, index, IJobIndex.MaxIndexLength);
                Add(command.Parameters, "value", SqlDbType.NVarChar, value, IJobIndex.MaxValueLength);
                return await ReadSingleAsync(command, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch, in a transaction, which locks the job's row before it decides, so adds to one job take turns. The tag
    /// is appended to the job's tags array and its entry inserted in the secondary index, unless the index already holds
    /// it. Another namespace's job is not held by the attempt, as an id never created.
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

        var row = await InTransactionAsync<(bool Had, bool Added)?>(
            "job tag add",
            async (connection, transaction) =>
            {
                (bool Had, bool Added)? read;
                await using (var command = Command(_sql.AddJobTag, connection, transaction))
                {
                    Add(command.Parameters, "id", SqlDbType.BigInt, id);
                    Add(command.Parameters, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                    Add(command.Parameters, "tag", SqlDbType.NVarChar, tag, NewJob.MaxTagLength);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    read = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? (reader.GetBoolean(0), reader.GetBoolean(1)) : null;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return read;
            },
            ct).ConfigureAwait(false);
        if (row is not { } decided)
        {
            return false;
        }

        if (decided.Had || decided.Added)
        {
            return true;
        }

        throw new ArgumentException(
            $"Job {jobId} already carries {NewJob.MaxTagCount} tags, the most a job carries, so the tag was not added.", nameof(tag));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One batch in one transaction, one round trip with its commit. It locks the job's row while the run holds it, so
    /// appends to one job take turns, and then stores the lines that fit after the last one committed, with the log's
    /// size and mark. The lines are one JSON parameter, an array of one object per line. The sizes are the lines' own
    /// <see cref="JobLogLine.Size"/>. Another namespace's job is not held by the run, as an id never created.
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

        var lines = JsonText.Write(writer => WriteLogLines(writer, append.Lines));
        return await InTransactionAsync(
            "job log append",
            async (connection, transaction) =>
            {
                bool? truncated;
                await using (var command = Command(_sql.AppendJobLog, connection, transaction))
                {
                    var p = command.Parameters;
                    Add(p, "id", SqlDbType.BigInt, id);
                    Add(p, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                    Add(p, "limit", SqlDbType.BigInt, append.Limit);
                    Add(p, "truncated", SqlDbType.Bit, append.Truncated);
                    Add(p, "lines", SqlDbType.NVarChar, lines, MaxText);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    truncated = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false) ? reader.GetBoolean(0) : null;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return truncated switch
                {
                    null => JobLogAppendOutcome.NotHeld,
                    true => JobLogAppendOutcome.Truncated,
                    false => JobLogAppendOutcome.Appended,
                };
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>The lines of an append as the JSON array <see cref="StoreSql.AppendJobLog"/> reads, one object per line.</summary>
    private static void WriteLogLines(Utf8JsonWriter writer, IReadOnlyList<JobLogLine> lines)
    {
        writer.WriteStartArray();
        foreach (var line in lines)
        {
            writer.WriteStartObject();
            writer.WriteNumber("attempt", line.Attempt);
            writer.WriteNumber("logged_at", line.At.UtcTicks);
            writer.WriteNumber("level", (int)line.Level);
            writer.WriteString("category", line.Category);
            writer.WriteString("message", line.Message);
            writer.WriteString("exception", line.Exception);
            writer.WriteNumber("size", line.Size);
            writer.WritePropertyName("property_keys");
            JsonText.WriteArray(writer, line.Properties.Select(static property => property.Key));
            writer.WritePropertyName("property_values");
            JsonText.WriteArray(writer, line.Properties.Select(static property => property.Value));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <inheritdoc/>
    /// <remarks>One statement, so the lines, the size and the mark are read together.</remarks>
    public async Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        return await OnConnectionAsync<JobLog?>(
            "job log read",
            async connection =>
            {
                await using var command = Command(_sql.GetJobLog, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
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
                while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false));

                return new JobLog { Lines = lines, Truncated = truncated, Size = size };
            },
            ct).ConfigureAwait(false);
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

        return await OnConnectionAsync(
            "job progress",
            async connection =>
            {
                await using var command = Command(_sql.SetJobProgress, connection);
                Add(command.Parameters, "id", SqlDbType.BigInt, id);
                Add(command.Parameters, "lease_token", SqlDbType.NVarChar, leaseToken, ClaimedJob.MaxLeaseTokenLength);
                Add(command.Parameters, "fraction", SqlDbType.Float, fraction);
                Add(command.Parameters, "message", SqlDbType.NVarChar, message, MaxText);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false) == 1;
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the idle connections of the store's pool, which every store <see cref="ForNamespace"/> gave shares, and
    /// makes every later call on any of them fail with <see cref="ObjectDisposedException"/>. Every call after the first
    /// does nothing, and so does every call on a store <see cref="ForNamespace"/> gave.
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

        // SqlClient keeps one pool per connection string for the whole process, so there is no pool of the store's own to
        // dispose. Clearing it closes the idle connections now, and those in use as they are returned; another user of
        // the same connection string only opens new ones.
        using var connection = new SqlConnection(_connectionString);
        SqlConnection.ClearPool(connection);
    }

    /// <summary>Waits for the migration lock, logging once when another session holds it.</summary>
    private async Task TakeMigrationLockAsync(SqlConnection connection, CancellationToken ct)
    {
        var resource = AppLockResource.Migration(_schema);
        if (await TakeSessionLockAsync(connection, resource, waitMilliseconds: 0, ct).ConfigureAwait(false))
        {
            return;
        }

        SqlServerLog.MigrationLockWaiting(_logger, _schema);

        // The wait has no limit of its own: it ends when the holder releases the lock or ends, or ct cancels it.
        if (!await TakeSessionLockAsync(connection, resource, waitMilliseconds: -1, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"SQL Server did not grant the migration lock of the Bellhop schema \"{_schema}\" although it was waited for without a limit.");
        }
    }

    /// <summary>
    /// Takes a session-owned exclusive application lock, waiting up to <paramref name="waitMilliseconds"/> (-1 for no
    /// limit). Returns false when the wait ran out; any other refusal, such as being chosen as a deadlock victim, fails.
    /// </summary>
    private async Task<bool> TakeSessionLockAsync(SqlConnection connection, string resource, int waitMilliseconds, CancellationToken ct)
    {
        const string Sql = """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = @wait_ms;
            SELECT @result;
            """;
        await using var command = Command(Sql, connection);
        Add(command.Parameters, "resource", SqlDbType.NVarChar, resource, AppLockResource.MaxLength);
        Add(command.Parameters, "wait_ms", SqlDbType.Int, waitMilliseconds);
        if (waitMilliseconds < 0)
        {
            command.CommandTimeout = 0;
        }

        // 0 granted at once and 1 after a wait; -1 the wait ran out; -2 cancelled, -3 a deadlock victim, -999 an error.
        var result = await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
        return result switch
        {
            >= 0 => true,
            -1 => false,
            _ => throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"SQL Server refused the application lock \"{resource}\" with sp_getapplock's result {result}.")),
        };
    }

    /// <summary>The stored schema version; 0 when the schema or its version table does not exist yet.</summary>
    private async Task<int> ReadStoredVersionAsync(SqlConnection connection, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, _sql.StoreStateTable, ct).ConfigureAwait(false))
        {
            return 0;
        }

        await using var command = Command(_sql.StoredVersion, connection);
        return await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
    }

    // OBJECT_ID answers null for a missing table, so an empty database leaves no error behind.
    private async Task<bool> TableExistsAsync(SqlConnection connection, string table, CancellationToken ct)
    {
        await using var command = Command("SELECT CAST(CASE WHEN OBJECT_ID(@table, N'U') IS NULL THEN 0 ELSE 1 END AS bit)", connection);
        Add(command.Parameters, "table", SqlDbType.NVarChar, table, ObjectNameLength);
        return await ReadSingleAsync(command, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false);
    }

    private async Task TakeControlsExclusiveAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(_sql.TakeControlsExclusive, connection, transaction);
        await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets a queue's pause and limit to what <paramref name="change"/> makes of the current ones, under the controls
    /// lock. A queue that is neither paused nor limited has no row.
    /// </summary>
    private Task<bool> ChangeQueueAsync(
        string queue, Func<QueueSettings?, (bool IsPaused, int? Limit)> change, CancellationToken ct) =>
        InTransactionAsync(
            "queue change",
            async (connection, transaction) =>
            {
                await TakeControlsExclusiveAsync(connection, transaction, ct).ConfigureAwait(false);

                QueueSettings? current;
                await using (var read = Command(_sql.GetQueue, connection, transaction))
                {
                    Add(read.Parameters, "name", SqlDbType.NVarChar, queue, NewJob.MaxQueueLength);
                    await using var reader = await read.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    current = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false)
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
                    Add(write.Parameters, "name", SqlDbType.NVarChar, queue, NewJob.MaxQueueLength);
                    if (keep)
                    {
                        Add(write.Parameters, "is_paused", SqlDbType.Bit, isPaused);
                        Add(write.Parameters, "concurrency_limit", SqlDbType.Int, limit);
                    }

                    await write.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct);

    /// <summary>
    /// Sets a key's throttle settings to what <paramref name="change"/> makes of the current ones, under the controls
    /// lock, so every claim judges the key wholly before the change or wholly after it, and no claim records a start of
    /// a rate limit being removed. A key with nothing set has no row.
    /// </summary>
    private Task<bool> ChangeThrottleAsync(string key, Func<ThrottleRow, ThrottleRow> change, CancellationToken ct) =>
        InTransactionAsync(
            "throttle change",
            async (connection, transaction) =>
            {
                await TakeControlsExclusiveAsync(connection, transaction, ct).ConfigureAwait(false);

                ThrottleRow current;
                await using (var read = Command(_sql.GetThrottle, connection, transaction))
                {
                    Add(read.Parameters, "key", SqlDbType.NVarChar, key, NewJob.MaxThrottleKeyLength);
                    await using var reader = await read.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    current = await reader.ReadOrCancelAsync(ct).ConfigureAwait(false)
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
                    Add(write.Parameters, "key", SqlDbType.NVarChar, key, NewJob.MaxThrottleKeyLength);
                    if (keep)
                    {
                        Add(write.Parameters, "concurrency_key_max", SqlDbType.Int, next.ConcurrencyKeyMax);
                        Add(write.Parameters, "rate_limit", SqlDbType.Int, next.RateLimit?.Limit);
                        Add(write.Parameters, "window_ticks", SqlDbType.BigInt, next.RateLimit?.Window.Ticks);
                        Add(write.Parameters, "sliding", SqlDbType.Bit, next.RateLimit is { } limit ? limit.Kind == RateLimitWindow.Sliding : null);
                    }

                    await write.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                if (current.RateLimit is not null && next.RateLimit is null)
                {
                    await using var forget = Command(_sql.DeleteThrottleStarts, connection, transaction);
                    Add(forget.Parameters, "key", SqlDbType.NVarChar, key, NewJob.MaxThrottleKeyLength);
                    await forget.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            },
            ct);

    private Task<bool> ChangeIndexAsync(string sql, JobId jobId, string index, string value, CancellationToken ct) =>
        OnConnectionAsync(
            "index change",
            async connection =>
            {
                await using var command = Command(sql, connection);
                Add(command.Parameters, "index_name", SqlDbType.NVarChar, index, IJobIndex.MaxIndexLength);
                Add(command.Parameters, "value", SqlDbType.NVarChar, value, IJobIndex.MaxValueLength);
                Add(command.Parameters, "job_id", SqlDbType.NVarChar, jobId.Value, JobId.MaxLength);
                return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false) == 1;
            },
            ct);

    /// <summary>
    /// Runs a claim batch in a transaction of its own, whose one row says whether the lease fits and holds the claimed
    /// job or nulls, how long it waited, and, for <see cref="StoreSql.ClaimJobById"/>, the outcome. A batch chosen as a
    /// deadlock's victim, by SQL Server or by sp_getapplock, is rolled back whole and claims nothing, so it runs again, a
    /// few times at most.
    /// </summary>
    private Task<(ClaimedJob? Claimed, JobClaimByIdOutcome? Outcome)> ClaimAsync(
        string sql, Action<SqlParameterCollection> addParameters, string leaseParamName, TimeSpan leaseDuration, CancellationToken ct) =>
        InTransactionAsync<(ClaimedJob? Claimed, JobClaimByIdOutcome? Outcome)>(
            "claim",
            async (connection, transaction) =>
            {
                ClaimedJob? claimed = null;
                JobClaimByIdOutcome? outcome = null;
                await using (var command = Command(sql, connection, transaction))
                {
                    addParameters(command.Parameters);
                    await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
                    if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
                    {
                        throw NoRow();
                    }

                    if (!reader.GetBoolean(0))
                    {
                        throw LeasePastLatestTime(leaseParamName, leaseDuration);
                    }

                    if (!reader.IsDBNull(1))
                    {
                        claimed = new ClaimedJob(
                            ReadJob(reader, 1), reader.GetString(21), TimeSpan.FromTicks(reader.GetInt64(1 + StoreSql.JobColumnCount)));
                    }

                    if (reader.FieldCount > 2 + StoreSql.JobColumnCount)
                    {
                        outcome = (JobClaimByIdOutcome)reader.GetInt32(2 + StoreSql.JobColumnCount);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return (claimed, outcome);
            },
            ct);

    /// <summary>
    /// Runs <paramref name="body"/> in a transaction of its own on a connection of its own, which the body commits when
    /// it means to; leaving without a commit rolls back. A run chosen as a deadlock's victim, by SQL Server or by
    /// sp_getapplock, is rolled back whole and changes nothing, so it runs again in a new transaction, a few times at most;
    /// every body is safe to run again, as each decides from what it reads.
    /// </summary>
    internal Task<T> InTransactionAsync<T>(
        string operation, Func<SqlConnection, SqlTransaction, Task<T>> body, CancellationToken ct) =>
        RunAgainAfterDeadlockAsync(
            operation,
            async () =>
            {
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                return await body(connection, transaction).ConfigureAwait(false);
            });

    /// <summary>
    /// Runs <paramref name="body"/> on a connection of its own with no transaction, so each statement it sends commits on
    /// its own. With READ_COMMITTED_SNAPSHOT off a plain read takes shared locks, so it too can be chosen as a deadlock's
    /// victim; SQL Server then rolls back that statement whole, so the body runs again on a new connection, as
    /// <see cref="InTransactionAsync"/> runs a transaction again. Every body only reads, or writes with one statement.
    /// </summary>
    internal Task<T> OnConnectionAsync<T>(string operation, Func<SqlConnection, Task<T>> body, CancellationToken ct) =>
        RunAgainAfterDeadlockAsync(
            operation,
            async () =>
            {
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                return await body(connection).ConfigureAwait(false);
            });

    /// <summary>
    /// Runs <paramref name="run"/>, and again after a run chosen as a deadlock's victim, by SQL Server or by sp_getapplock,
    /// which changed nothing, logging each; the last of <see cref="MaxDeadlockAttempts"/> runs fails with its own error.
    /// </summary>
    private async Task<T> RunAgainAfterDeadlockAsync<T>(string operation, Func<Task<T>> run)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await run().ConfigureAwait(false);
            }
            catch (SqlException exception) when (IsDeadlock(exception) && attempt < MaxDeadlockAttempts)
            {
                SqlServerLog.DeadlockRetried(_logger, operation, attempt);
            }
        }
    }

    /// <summary>
    /// Cancels a job as <see cref="CancelJobAsync"/> does, with its awaiting continuations, in the caller's transaction,
    /// in one round trip.
    /// </summary>
    private async Task<JobCancellation?> CancelAsync(
        SqlConnection connection, SqlTransaction transaction, long id, string node, JobTransitionReason reason, JobState? onlyState, CancellationToken ct)
    {
        await using var command = Command(_sql.CancelJob, connection, transaction);
        Add(command.Parameters, "id", SqlDbType.BigInt, id);
        Add(command.Parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
        Add(command.Parameters, "reason", SqlDbType.Int, (int)reason);
        Add(command.Parameters, "only_state", SqlDbType.Int, (int?)onlyState);
        await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var (job, previous, changed) = (ReadJob(reader, 1), (JobState)reader.GetInt32(1 + StoreSql.JobColumnCount), reader.GetBoolean(0));
        await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
        return new JobCancellation(job, previous, changed, await ReadResolvedAsync(reader, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Reads the two results of a finishing write's resolution (the continuations moved, then the batches moved), from
    /// the reader's current result on.
    /// </summary>
    private static async Task<ResolvedContinuations> ReadResolvedAsync(SqlDataReader reader, CancellationToken ct)
    {
        var jobs = new List<JobInfo>();
        while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
        {
            jobs.Add(ReadJob(reader, 0));
        }

        await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
        var batches = await ReadMovedBatchesAsync(reader, jobs, ct).ConfigureAwait(false);
        return jobs.Count == 0 && batches.Count == 0 ? ResolvedContinuations.None : new ResolvedContinuations(jobs, batches);
    }

    /// <summary>
    /// Reads the batches a batch move moved, from the reader's current result, and adds the continuations they released
    /// to <paramref name="released"/>.
    /// </summary>
    private static async Task<IReadOnlyList<BatchInfo>> ReadMovedBatchesAsync(SqlDataReader reader, List<JobInfo> released, CancellationToken ct)
    {
        var batches = new List<BatchInfo>();
        while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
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

    /// <summary>
    /// Reads the continuations the removal of jobs or batches cancelled, each with the store id of the removed job or
    /// batch whose removal reached it, from the reader's current result.
    /// </summary>
    private static async Task<IReadOnlyList<(JobInfo Job, long? RootJob, long? RootBatch)>> ReadOrphansAsync(SqlDataReader reader, CancellationToken ct)
    {
        var rootJob = StoreSql.JobColumnCount + 2;
        var orphans = new List<(JobInfo, long?, long?)>();
        while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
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
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var creations = new List<JobCreation>(steps.Count);
        (long Id, JobState State)? previous = null;

        // Every step is created at the first one's time, as PostgreSQL's now() is fixed for the chain's transaction.
        DateTimeOffset? at = null;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var (state, reason) = previous is { } before
                ? ContinuationRules.Resolve(before.State, ContinuationCondition.OnSuccess) ?? (JobState.Awaiting, JobTransitionReason.Created)
                : (JobState.Enqueued, JobTransitionReason.Created);
            var plan = new StoredJobPlan(
                step,
                state,
                reason,
                previous is null ? null : ContinuationCondition.OnSuccess,
                previous is { } parent ? ToJobId(parent.Id).Value : step.ParentId?.Value,
                previous?.Id);
            var stored = await CreateStoredJobAsync(connection, transaction, plan, node, at, ct).ConfigureAwait(false);
            at ??= stored.At;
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
            // since the step read it no longer holds the key, so the chain is decided again, and that step is created.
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
    private async Task<JobState?> LockContinuationParentAsync(SqlConnection connection, SqlTransaction transaction, long id, CancellationToken ct)
    {
        await using var command = Command(_sql.LockContinuationParent, connection, transaction);
        Add(command.Parameters, "id", SqlDbType.BigInt, id);
        return await ReadSingleAsync(command, static reader => reader.IsDBNull(0) ? (JobState?)null : (JobState)reader.GetInt32(0), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Stores a continuation or a chain step as <paramref name="plan"/> says, in the caller's transaction, at
    /// <paramref name="at"/> or, when null, at the statement's time; or, when an active job holds its unique key, stores
    /// nothing and returns that job's id. A run that loses the unique index to a create it could not see is repeated,
    /// and then finds that create's job.
    /// </summary>
    private async Task<StoredJob> CreateStoredJobAsync(
        SqlConnection connection, SqlTransaction transaction, StoredJobPlan plan, string node, DateTimeOffset? at, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxKeyAttempts; attempt++)
        {
            await using var command = Command(_sql.StoreJobs, connection, transaction);
            AddStoredJobs(command.Parameters, [plan], batchId: null, at, node);
            var stored = await ReadAllAsync(command, ReadStoredJob, ct).ConfigureAwait(false);
            if (stored is [{ } decided])
            {
                return decided;
            }
        }

        throw KeyKeptChanging();
    }

    /// <summary>
    /// Stores jobs of a batch in the caller's transaction, all in one round trip, each as planned and at the batch's
    /// creation time, and adds one creation per job decided to <paramref name="creations"/>. Returns true when every job
    /// was decided; false when a job under <see cref="DuplicatePolicy.Error"/> found its key held, its creation being the
    /// last added; null when a job lost the unique index to a create it could not see, so the batch must be created
    /// again. The caller rolls back on anything but true.
    /// </summary>
    private async Task<bool?> StoreJobsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        IReadOnlyList<StoredJobPlan> planned,
        long batchId,
        DateTimeOffset createdAt,
        string node,
        List<JobCreation> creations,
        CancellationToken ct)
    {
        if (planned.Count == 0)
        {
            return true;
        }

        IReadOnlyList<StoredJob?> stored;
        await using (var command = Command(_sql.StoreJobs, connection, transaction))
        {
            AddStoredJobs(command.Parameters, planned, batchId, createdAt, node);
            stored = await ReadAllAsync(command, ReadStoredJob, ct).ConfigureAwait(false);
        }

        for (var i = 0; i < stored.Count; i++)
        {
            switch (stored[i])
            {
                case null:
                    return null;
                case { IsCreated: true } created:
                    creations.Add(new JobCreation(ToJobId(created.Id), JobCreationOutcome.Created, planned[i].State));
                    break;
                case { } holder:
                    creations.Add(new JobCreation(ToJobId(holder.Id), JobCreationOutcome.Duplicate));
                    if (planned[i].Job.DuplicatePolicy == DuplicatePolicy.Error)
                    {
                        return false;
                    }

                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// The parameters of <see cref="StoreSql.StoreJobs"/>: the jobs as one JSON array, in order, and the time they are
    /// created at, or null for the statement's own.
    /// </summary>
    private static void AddStoredJobs(
        SqlParameterCollection parameters, IReadOnlyList<StoredJobPlan> planned, long? batchId, DateTimeOffset? at, string node)
    {
        Add(parameters, "jobs", SqlDbType.NVarChar, JsonText.Write(writer => WriteStoredJobs(writer, planned)), MaxText);
        Add(parameters, "batch_id", SqlDbType.BigInt, batchId);
        AddTime(parameters, "at", at);
        Add(parameters, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
    }

    private static void WriteStoredJobs(Utf8JsonWriter writer, IReadOnlyList<StoredJobPlan> planned)
    {
        writer.WriteStartArray();
        foreach (var (job, state, reason, condition, parentId, continues) in planned)
        {
            writer.WriteStartObject();
            writer.WriteString("name", job.Name);
            writer.WriteString("queue", job.Queue);
            writer.WriteNumber("priority", job.Priority);
            writer.WriteString("payload", job.Payload);
            writer.WriteNumber("max_attempts", job.MaxAttempts);
            writer.WritePropertyName("retry_delay_ticks");
            JsonText.WriteTicks(writer, job.RetryDelays);
            writer.WriteNumber("timeout_ticks", job.Timeout.Ticks);
            writer.WriteString("parent_id", parentId);
            writer.WriteString("trace_parent", job.TraceParent);
            writer.WriteString("trace_state", job.TraceState);
            writer.WriteString("unique_key", job.UniqueKey);
            writer.WriteBoolean("rejects_duplicate", job.DuplicatePolicy == DuplicatePolicy.Error);
            writer.WriteString("concurrency_key", job.ConcurrencyKey);
            writer.WriteString("rate_limit_key", job.RateLimitKey);
            writer.WriteBoolean("long_running", job.IsLongRunning);
            writer.WritePropertyName("tags");
            JsonText.WriteArray(writer, job.Tags);
            writer.WriteString("correlation_id", job.CorrelationId);
            writer.WritePropertyName("parameters");
            JsonText.WriteObject(writer, job.Parameters);
            writer.WriteNumber("state", (int)state);
            writer.WriteNumber("reason", (int)reason);
            if (condition is { } value)
            {
                writer.WriteNumber("condition", (int)value);
            }

            if (continues is { } id)
            {
                writer.WriteNumber("continues", id);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// Reads a row of <see cref="StoreSql.StoreJobs"/>: the job created, or the holder of its key, with the time the
    /// statement created at; null when the batch lost the unique index to a create it could not see, and must run again.
    /// </summary>
    private static StoredJob? ReadStoredJob(SqlDataReader reader) =>
        !reader.IsDBNull(0) ? new StoredJob(reader.GetInt64(0), IsCreated: true, ReadTime(reader, 2))
        : !reader.IsDBNull(1) ? new StoredJob(reader.GetInt64(1), IsCreated: false, ReadTime(reader, 2))
        : null;

    internal static async Task<IReadOnlyList<T>> ReadAllAsync<T>(SqlCommand command, Func<SqlDataReader, T> read, CancellationToken ct)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
        while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    /// <summary>Reads a job from the columns <see cref="StoreSql"/> lists, starting at <paramref name="first"/>.</summary>
    private static JobInfo ReadJob(SqlDataReader reader, int first) => new()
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
        RetryDelays = JsonText.ReadTicks(reader.GetString(first + 11)),
        Timeout = TimeSpan.FromTicks(reader.GetInt64(first + 12)),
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
        Tags = JsonText.ReadArray(reader.GetString(first + 28)) is { Length: > 0 } tags ? Array.AsReadOnly(tags) : JobTags.None,
        CorrelationId = ReadText(reader, first + 29),
        Progress = ReadProgress(reader, first + 30),
    };

    /// <summary>Reads a job's progress from its four columns, starting at <paramref name="first"/>; null when none was reported.</summary>
    private static JobProgress? ReadProgress(SqlDataReader reader, int first) => reader.IsDBNull(first)
        ? null
        : new JobProgress
        {
            Fraction = reader.GetDouble(first),
            Message = ReadText(reader, first + 1),
            Attempt = reader.GetInt32(first + 2),
            ReportedAt = ReadTime(reader, first + 3),
        };

    /// <summary>Reads a log line from the columns <see cref="StoreSql.GetJobLog"/> selects for one.</summary>
    private static JobLogLine ReadLogLine(SqlDataReader reader)
    {
        var keys = JsonText.ReadArray(reader.GetString(7));
        var values = JsonText.ReadNullableArray(reader.GetString(8));
        var properties = new KeyValuePair<string, string?>[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            properties[i] = new(keys[i], values[i]);
        }

        return new JobLogLine
        {
            Attempt = reader.GetInt32(2),
            At = ReadTime(reader, 3),
            Level = (LogLevel)reader.GetInt16(4),
            Category = reader.GetString(5),
            Message = reader.GetString(6),
            Properties = properties,
            Exception = ReadText(reader, 9),
        };
    }

    /// <summary>Reads a batch from the columns <see cref="StoreSql"/> lists for one, starting at <paramref name="first"/>.</summary>
    private static BatchInfo ReadBatch(SqlDataReader reader, int first) => new()
    {
        Id = ToBatchId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        State = (BatchState)reader.GetInt32(first + 2),
        MemberCount = reader.GetInt32(first + 3),
        CreatedAt = ReadTime(reader, first + 4),
    };

    private static JobTransition ReadTransition(SqlDataReader reader) => new()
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

    private static async Task<T> ReadSingleAsync<T>(SqlCommand command, Func<SqlDataReader, T> read, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
        {
            throw NoRow();
        }

        return read(reader);
    }

    private static InvalidOperationException NoRow() =>
        new("A statement of the Bellhop SQL Server store returned no row where it always returns one; the schema may " +
            "have been changed by hand.");

    /// <summary>A datetime2 column, which the store always writes in UTC, as a time with offset zero.</summary>
    internal static DateTimeOffset ReadTime(SqlDataReader reader, int ordinal) => new(reader.GetDateTime(ordinal).Ticks, TimeSpan.Zero);

    private static DateTimeOffset? ReadOptionalTime(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ReadTime(reader, ordinal);

    private static string? ReadText(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static IReadOnlyDictionary<string, string> ReadParameters(string json)
    {
        var parameters = JsonText.ReadObject(json);
        return parameters.Count == 0 ? JobParameters.None : parameters;
    }

    /// <summary>A rate limit from its limit, window ticks and sliding columns, starting at <paramref name="first"/>; null when none is set.</summary>
    private static RateLimit? ReadRateLimit(SqlDataReader reader, int first) =>
        reader.IsDBNull(first)
            ? null
            : new RateLimit(
                reader.GetInt32(first),
                TimeSpan.FromTicks(reader.GetInt64(first + 1)),
                reader.GetBoolean(first + 2) ? RateLimitWindow.Sliding : RateLimitWindow.Fixed);

    /// <summary>An API key from the columns of <see cref="StoreSql.FindApiKey"/> and <see cref="StoreSql.GetApiKeys"/>.</summary>
    private static ApiKeyInfo ReadApiKey(SqlDataReader reader) => new()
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

    /// <summary>A node's record from the columns of <see cref="StoreSql.GetNodes"/>.</summary>
    private static NodeRecord ReadNode(SqlDataReader reader)
    {
        var recurring = JsonText.ReadObject(reader.GetString(2));
        return new NodeRecord
        {
            Node = reader.GetString(0),
            Names = JsonText.ReadArray(reader.GetString(1)).ToFrozenSet(StringComparer.Ordinal),
            RecurringJobs = recurring.Count == 0 ? ReadOnlyDictionary<string, string>.Empty : recurring,
            LastHeartbeatAt = ReadTime(reader, 3),
            Namespace = ReadText(reader, 4),
            StoppedAt = ReadOptionalTime(reader, 5),
        };
    }

    /// <summary>A node sample from the columns of <see cref="StoreSql.GetNodeSamples"/>.</summary>
    private static NodeSample ReadNodeSample(SqlDataReader reader) => new()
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

    /// <summary>A launch from the columns of <see cref="StoreSql.GetLaunches"/>.</summary>
    private static LaunchInfo ReadLaunch(SqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Kind = (LaunchKind)reader.GetInt32(1),
        JobName = reader.GetString(2),
        JobId = reader.IsDBNull(3) ? null : ToJobId(reader.GetInt64(3)),
        RecurringJobName = reader.IsDBNull(4) ? null : reader.GetString(4),
        LaunchedBy = reader.GetString(5),
        LaunchedAt = ReadTime(reader, 6),
    };

    /// <summary>A time as a datetime2(7) parameter in UTC, every tick kept; null for none.</summary>
    internal static void AddTime(SqlParameterCollection parameters, string name, DateTimeOffset? value) =>
        parameters.Add(new SqlParameter($"@{name}", SqlDbType.DateTime2)
        {
            Scale = 7,
            Value = value is { } time ? new DateTime(time.UtcTicks, DateTimeKind.Utc) : DBNull.Value,
        });

    /// <summary>
    /// Adds a parameter. Text parameters take the length of the column they are compared with (-1 for nvarchar(max)), so
    /// SQL Server caches one plan for a statement rather than one per length of the value.
    /// </summary>
    internal static void Add(SqlParameterCollection parameters, string name, SqlDbType type, object? value, int size = 0) =>
        parameters.Add(new SqlParameter($"@{name}", type, size) { Value = value ?? DBNull.Value });

    /// <summary>Opens a connection from the store's pool; fails once the store that owns the pool is disposed.</summary>
    internal Task<SqlConnection> OpenConnectionAsync(CancellationToken ct) => OpenConnectionAsync(_connectionString, ct);

    private async Task<SqlConnection> OpenConnectionAsync(string connectionString, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _owner._disposed) != 0, this);
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenOrCancelAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Every command the store runs is made by the method below, which gives it the store's namespace as @namespace, so no
    // statement can run without it. A statement that does not name it ignores it.

    /// <summary>A command on the caller's connection and transaction, with the store's namespace.</summary>
    private SqlCommand Command(string sql, SqlConnection connection, SqlTransaction? transaction = null)
    {
        var command = new SqlCommand(sql, connection, transaction);
        AddNamespace(command.Parameters);
        return command;
    }

    private void AddNamespace(SqlParameterCollection parameters) =>
        Add(parameters, "namespace", SqlDbType.NVarChar, _namespace, StoreNamespace.MaxLength);

    /// <summary>The transaction's connection, once it is known to be open and the transaction not completed.</summary>
    /// <exception cref="ArgumentException">The transaction has completed, or its connection is not open.</exception>
    private static SqlConnection OpenConnectionOf(SqlTransaction transaction)
    {
        // SqlClient lets go of the connection once the transaction is committed, rolled back or disposed.
        if (transaction.Connection is not { } connection)
        {
            throw new ArgumentException(
                "The transaction has completed: it was committed, rolled back or disposed, so the job cannot be created in " +
                "it, and nothing was written. Create the job in a transaction that is still open.",
                nameof(transaction));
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
    /// is on. The store's own is read again before a refusal, since a restore or a failover can change it.
    /// </summary>
    /// <exception cref="ArgumentException">The transaction is on another database.</exception>
    private async Task RequireStoreDatabaseAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
    {
        // The same round trip takes the create's savepoint, which the transaction keeps harmlessly when it is refused.
        DatabaseIdentity theirs;
        await using (var command = Command(StoreSql.ReadDatabaseIdentityAndSaveCreate, connection, transaction))
        {
            theirs = await ReadSingleAsync(command, DatabaseIdentity.Read, ct).ConfigureAwait(false);
        }

        var ours = _databaseIdentity;
        if (ours is null || ours != theirs)
        {
            await using var own = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = Command(StoreSql.ReadDatabaseIdentity, own);
            ours = await ReadSingleAsync(command, DatabaseIdentity.Read, ct).ConfigureAwait(false);
            _databaseIdentity = ours;
        }

        if (ours != theirs)
        {
            throw new ArgumentException(
                "The transaction is on a connection to a different database than the SQL Server store's, so a job created " +
                "in it would never reach the store's workers, and nothing was written. Create the job in a transaction on " +
                "the store's own database, or leave the transaction out.",
                nameof(transaction));
        }
    }

    // A batch that lost the unique index over the active jobs' keys says so with an error of its own, by number, as the
    // text of SQL Server's duplicate-key error is in the session's language.
    private static bool IsLostKeyRace(SqlException exception) => exception.Number == StoreSql.LostKeyRaceError;

    // A deadlock's victim, as SQL Server reports it or as a batch reports sp_getapplock's.
    private static bool IsDeadlock(SqlException exception) => exception.Number is DeadlockVictim or StoreSql.AppLockDeadlockError;

    /// <summary>
    /// Whether a call's run that failed as a deadlock's victim is run again, counting and logging it when it is. A call
    /// counts its deadlocks apart from the runs it lost on the unique index, and, as in <see cref="InTransactionAsync"/>,
    /// the last of <see cref="MaxDeadlockAttempts"/> deadlocks fails the call with its own error.
    /// </summary>
    private bool RetriesDeadlock(SqlException exception, string operation, ref int deadlocks)
    {
        if (!IsDeadlock(exception) || deadlocks >= MaxDeadlockAttempts - 1)
        {
            return false;
        }

        deadlocks++;
        SqlServerLog.DeadlockRetried(_logger, operation, deadlocks);
        return true;
    }

    private static InvalidOperationException KeyKeptChanging() =>
        new("The SQL Server store could not decide on a unique key: the job holding it changed on every attempt. Nothing " +
            "was stored or changed by this call; try it again.");

    private static bool TryParseId(JobId jobId, out long id)
    {
        id = 0;
        return jobId.Value.Length == IdLength
            && long.TryParse(jobId.Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    private static JobId ToJobId(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));

    /// <summary>The holders' ids from the comma-separated list <see cref="StoreSql.GetThrottleKeys"/> gives, in its order.</summary>
    private static JobId[] ReadHolders(string ids) =>
        Array.ConvertAll(ids.Split(','), static id => ToJobId(long.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture)));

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

    /// <summary>The parameters as a JSON object, after the checks every store makes; null for none, which keeps the stored ones.</summary>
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

        return JsonText.Object(parameters);
    }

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

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }

    /// <summary>
    /// Takes the occurrences lock of the recurring job name for the rest of the caller's transaction, and returns the
    /// database's time once it is held, which the transaction's occurrence writes are made at.
    /// </summary>
    private async Task<DateTimeOffset> LockOccurrencesAsync(SqlConnection connection, SqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var command = Command(_sql.TakeOccurrencesLock, connection, transaction);
        Add(command.Parameters, "resource", SqlDbType.NVarChar, AppLockResource.Occurrences(_schema, name), AppLockResource.MaxLength);
        return await ReadSingleAsync(command, static reader => ReadTime(reader, 0), ct).ConfigureAwait(false);
    }

    private async Task<bool> RecurringJobExistsAsync(SqlConnection connection, SqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var command = Command(_sql.RecurringJobExists, connection, transaction);
        Add(command.Parameters, "name", SqlDbType.NVarChar, name, NewJob.MaxNameLength);
        return await ReadSingleAsync(command, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false);
    }

    /// <summary>The name's waiting occurrences, and its started ones whose job is still active, oldest first.</summary>
    private async Task<IReadOnlyList<OpenOccurrence>> ReadOpenOccurrencesAsync(
        SqlConnection connection, SqlTransaction transaction, string name, CancellationToken ct)
    {
        await using var command = Command(_sql.GetOpenOccurrences, connection, transaction);
        Add(command.Parameters, "name", SqlDbType.NVarChar, name, NewJob.MaxNameLength);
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
    /// in-memory store does, in the caller's transaction, at <paramref name="at"/>, or at the time the name's lock was
    /// taken when null.
    /// </summary>
    private async Task<OccurrenceDecision> DecideAsync(
        SqlConnection connection, SqlTransaction transaction, NewOccurrence occurrence, string node, DateTimeOffset? at, CancellationToken ct)
    {
        var name = occurrence.RecurringJobName;
        var locked = await LockOccurrencesAsync(connection, transaction, name, ct).ConfigureAwait(false);
        var now = at ?? locked;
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
                connection, transaction, name, RecurringOccurrenceState.Started, skipReason: null, occurrence.ScheduledFor, job: null, now, ct).ConfigureAwait(false);
            var started = await StartAsync(connection, transaction, id, occurrence.Job, open, node, now, cancellations, ct).ConfigureAwait(false);
            return new OccurrenceDecision(Occurrence(id, name, RecurringOccurrenceState.Started, scheduledFor, started.Id, null), started, cancellations);
        }

        if (occurrence.OverlapPolicy == OverlapPolicy.Queue &&
            open.Count(static o => o.State == RecurringOccurrenceState.Waiting) < occurrence.MaxQueuedOccurrences)
        {
            var (waiting, waitingFor) = await InsertOccurrenceAsync(
                connection, transaction, name, RecurringOccurrenceState.Waiting, skipReason: null, occurrence.ScheduledFor, occurrence.Job, now, ct).ConfigureAwait(false);
            return new OccurrenceDecision(Occurrence(waiting, name, RecurringOccurrenceState.Waiting, waitingFor, null, null), job: null, cancellations: []);
        }

        var reason = occurrence.OverlapPolicy == OverlapPolicy.Queue ? RecurringOccurrenceSkipReason.QueueFull : RecurringOccurrenceSkipReason.Overlap;
        var (skipped, skippedFor) = await InsertOccurrenceAsync(
            connection, transaction, name, RecurringOccurrenceState.Skipped, reason, occurrence.ScheduledFor, job: null, now, ct).ConfigureAwait(false);
        return new OccurrenceDecision(Occurrence(skipped, name, RecurringOccurrenceState.Skipped, skippedFor, null, reason), job: null, cancellations: []);
    }

    /// <summary>
    /// Starts the name's earliest waiting occurrence when none created before it is in the way; null when it must wait
    /// on, or another node started it first.
    /// </summary>
    private async Task<OccurrenceDecision?> StartTurnAsync(
        SqlConnection connection, SqlTransaction transaction, string name, string node, DateTimeOffset at, CancellationToken ct)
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
            Add(command.Parameters, "occurrence_id", SqlDbType.BigInt, first.Id);
            (scheduledFor, job) = await ReadSingleAsync(
                command,
                static reader => (ReadTime(reader, 0), new NewJob(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    parentId: ReadText(reader, 8) is { } parent ? new JobId(parent) : null,
                    traceParent: ReadText(reader, 9),
                    traceState: ReadText(reader, 10),
                    maxAttempts: reader.GetInt32(5),
                    retryDelays: JsonText.ReadTicks(reader.GetString(6)),
                    timeout: TimeSpan.FromTicks(reader.GetInt64(7)),
                    concurrencyKey: ReadText(reader, 11),
                    rateLimitKey: ReadText(reader, 12),
                    isLongRunning: reader.GetBoolean(13),
                    tags: JsonText.ReadArray(reader.GetString(14)),
                    correlationId: ReadText(reader, 15),
                    parameters: ReadParameters(reader.GetString(16)))),
                ct).ConfigureAwait(false);
        }

        var cancellations = new List<JobCancellation>();
        var started = await StartAsync(connection, transaction, first.Id, job, earlier, node, at, cancellations, ct).ConfigureAwait(false);
        return new OccurrenceDecision(
            Occurrence(first.Id, name, RecurringOccurrenceState.Started, scheduledFor, started.Id, null), started, cancellations);
    }

    /// <summary>
    /// Enqueues the occurrence's job and records the occurrence started with it, then supersedes the Unroutable jobs of
    /// the occurrences created before it, in the caller's transaction.
    /// </summary>
    private async Task<JobInfo> StartAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long occurrenceId,
        NewJob job,
        IReadOnlyList<OpenOccurrence> earlier,
        string node,
        DateTimeOffset at,
        List<JobCancellation> cancellations,
        CancellationToken ct)
    {
        JobInfo started;
        await using (var command = Command(_sql.StartOccurrence, connection, transaction))
        {
            var p = command.Parameters;
            Add(p, "name", SqlDbType.NVarChar, job.Name, NewJob.MaxNameLength);
            Add(p, "queue", SqlDbType.NVarChar, job.Queue, NewJob.MaxQueueLength);
            Add(p, "priority", SqlDbType.Int, job.Priority);
            Add(p, "payload", SqlDbType.NVarChar, job.Payload, MaxText);
            Add(p, "max_attempts", SqlDbType.Int, job.MaxAttempts);
            Add(p, "retry_delay_ticks", SqlDbType.NVarChar, JsonText.Ticks(job.RetryDelays), MaxText);
            Add(p, "timeout_ticks", SqlDbType.BigInt, job.Timeout.Ticks);
            Add(p, "parent_id", SqlDbType.NVarChar, job.ParentId?.Value, JobId.MaxLength);
            Add(p, "trace_parent", SqlDbType.NVarChar, job.TraceParent, MaxText);
            Add(p, "trace_state", SqlDbType.NVarChar, job.TraceState, NewJob.MaxTraceStateLength);
            Add(p, "concurrency_key", SqlDbType.NVarChar, job.ConcurrencyKey, NewJob.MaxThrottleKeyLength);
            Add(p, "rate_limit_key", SqlDbType.NVarChar, job.RateLimitKey, NewJob.MaxThrottleKeyLength);
            Add(p, "long_running", SqlDbType.Bit, job.IsLongRunning);
            Add(p, "tags", SqlDbType.NVarChar, JsonText.Array(job.Tags), MaxText);
            Add(p, "correlation_id", SqlDbType.NVarChar, job.CorrelationId, NewJob.MaxCorrelationIdLength);
            Add(p, "parameters", SqlDbType.NVarChar, JsonText.Object(job.Parameters), MaxText);
            Add(p, "occurrence_id", SqlDbType.BigInt, occurrenceId);
            Add(p, "node", SqlDbType.NVarChar, node, JobTransition.MaxNodeLength);
            AddTime(p, "at", at);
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
        SqlConnection connection,
        SqlTransaction transaction,
        string name,
        RecurringOccurrenceState state,
        RecurringOccurrenceSkipReason? skipReason,
        DateTimeOffset? scheduledFor,
        NewJob? job,
        DateTimeOffset at,
        CancellationToken ct)
    {
        await using var command = Command(_sql.InsertOccurrence, connection, transaction);
        var p = command.Parameters;
        Add(p, "name", SqlDbType.NVarChar, name, NewJob.MaxNameLength);
        Add(p, "state", SqlDbType.Int, (int)state);
        Add(p, "skip_reason", SqlDbType.Int, (int?)skipReason);
        AddTime(p, "scheduled_for", scheduledFor);
        Add(p, "job_name", SqlDbType.NVarChar, job?.Name, NewJob.MaxNameLength);
        Add(p, "payload", SqlDbType.NVarChar, job?.Payload, MaxText);
        Add(p, "queue", SqlDbType.NVarChar, job?.Queue, NewJob.MaxQueueLength);
        Add(p, "priority", SqlDbType.Int, job?.Priority);
        Add(p, "max_attempts", SqlDbType.Int, job?.MaxAttempts);
        Add(p, "retry_delay_ticks", SqlDbType.NVarChar, job is null ? null : JsonText.Ticks(job.RetryDelays), MaxText);
        Add(p, "timeout_ticks", SqlDbType.BigInt, job?.Timeout.Ticks);
        Add(p, "parent_id", SqlDbType.NVarChar, job?.ParentId?.Value, JobId.MaxLength);
        Add(p, "trace_parent", SqlDbType.NVarChar, job?.TraceParent, MaxText);
        Add(p, "trace_state", SqlDbType.NVarChar, job?.TraceState, NewJob.MaxTraceStateLength);
        Add(p, "concurrency_key", SqlDbType.NVarChar, job?.ConcurrencyKey, NewJob.MaxThrottleKeyLength);
        Add(p, "rate_limit_key", SqlDbType.NVarChar, job?.RateLimitKey, NewJob.MaxThrottleKeyLength);
        Add(p, "long_running", SqlDbType.Bit, job?.IsLongRunning);
        Add(p, "tags", SqlDbType.NVarChar, job is null ? null : JsonText.Array(job.Tags), MaxText);
        Add(p, "correlation_id", SqlDbType.NVarChar, job?.CorrelationId, NewJob.MaxCorrelationIdLength);
        Add(p, "parameters", SqlDbType.NVarChar, job is null ? null : JsonText.Object(job.Parameters), MaxText);
        AddTime(p, "at", at);
        return await ReadSingleAsync(command, static reader => (reader.GetInt64(0), ReadTime(reader, 1)), ct).ConfigureAwait(false);
    }

    /// <summary>Skips up to <paramref name="maxCount"/> of the name's waiting occurrences, oldest first, recording the last as its outcome.</summary>
    private async Task<IReadOnlyList<RecurringOccurrence>> SkipWaitingAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string name,
        RecurringOccurrenceSkipReason reason,
        int maxCount,
        DateTimeOffset at,
        CancellationToken ct)
    {
        await using var command = Command(_sql.SkipWaitingOccurrences, connection, transaction);
        Add(command.Parameters, "name", SqlDbType.NVarChar, name, NewJob.MaxNameLength);
        Add(command.Parameters, "skip_reason", SqlDbType.Int, (int)reason);
        Add(command.Parameters, "max_count", SqlDbType.Int, maxCount);
        AddTime(command.Parameters, "at", at);
        return await ReadAllAsync(
            command,
            reader => Occurrence(reader.GetInt64(0), name, RecurringOccurrenceState.Skipped, ReadTime(reader, 1), null, reason),
            ct).ConfigureAwait(false);
    }

    /// <summary>Records the instants a write missed, with the occurrences it created for them as it decided them.</summary>
    private async Task<RecurringMiss> RecordMissAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string name,
        MissedInstants missed,
        IReadOnlyList<OccurrenceDecision> decisions,
        DateTimeOffset at,
        CancellationToken ct)
    {
        var occurrences = decisions.Take(missed.CatchUpOccurrences).Select(static d => d.Occurrence).ToArray();
        await using var command = Command(_sql.InsertMiss, connection, transaction);
        var p = command.Parameters;
        Add(p, "name", SqlDbType.NVarChar, name, NewJob.MaxNameLength);
        AddTime(p, "first_missed", missed.First);
        AddTime(p, "last_missed", missed.Last);
        Add(p, "missed_count", SqlDbType.BigInt, missed.Count);
        Add(p, "dropped_count", SqlDbType.BigInt, missed.Dropped);
        Add(p, "dropped_by", SqlDbType.Int, (int?)missed.DroppedBy);
        Add(p, "occurrence_ids", SqlDbType.NVarChar, JsonText.NullableNumbers(occurrences.Select(static o => (long?)o.Id)), MaxText);
        Add(p, "occurrence_states", SqlDbType.NVarChar, JsonText.NullableNumbers(occurrences.Select(static o => (long?)o.State)), MaxText);
        Add(p, "occurrence_skip_reasons", SqlDbType.NVarChar, JsonText.NullableNumbers(occurrences.Select(static o => (long?)o.SkipReason)), MaxText);
        Add(p, "occurrence_scheduled_for", SqlDbType.NVarChar, JsonText.NullableNumbers(occurrences.Select(static o => (long?)o.ScheduledFor.UtcTicks)), MaxText);
        Add(p, "occurrence_job_ids", SqlDbType.NVarChar, JsonText.NullableNumbers(occurrences.Select(static o => o.JobId is { } job && TryParseId(job, out var id) ? id : (long?)null)), MaxText);
        AddTime(p, "at", at);
        var (missId, recordedAt) = await ReadSingleAsync(command, static reader => (reader.GetInt64(0), ReadTime(reader, 1)), ct).ConfigureAwait(false);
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

    /// <summary>Reads a miss record from the columns <see cref="StoreSql.GetMisses"/> selects.</summary>
    private static RecurringMiss ReadMiss(SqlDataReader reader)
    {
        var name = reader.GetString(1);
        var ids = JsonText.ReadNumbers(reader.GetString(8));
        var states = JsonText.ReadNumbers(reader.GetString(9));
        var reasons = JsonText.ReadNumbers(reader.GetString(10));
        var times = JsonText.ReadNumbers(reader.GetString(11));
        var jobs = JsonText.ReadNumbers(reader.GetString(12));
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

    private static RecurringJobRecord ReadRecurringJob(SqlDataReader reader) => new()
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

    private static void AddRecurringJob(SqlParameterCollection parameters, RecurringJobRecord job)
    {
        Add(parameters, "name", SqlDbType.NVarChar, job.Name, NewJob.MaxNameLength);
        Add(parameters, "origin", SqlDbType.Int, (int)job.Origin);
        Add(parameters, "state", SqlDbType.Int, (int)job.State);
        Add(parameters, "state_before_orphan", SqlDbType.Int, (int?)job.StateBeforeOrphan);
        Add(parameters, "job_name", SqlDbType.NVarChar, job.JobName, NewJob.MaxNameLength);
        Add(parameters, "schedule", SqlDbType.NVarChar, job.Schedule, MaxText);
        Add(parameters, "time_mode", SqlDbType.Int, (int)job.TimeMode);
        Add(parameters, "time_zone", SqlDbType.NVarChar, job.TimeZone, MaxText);
        Add(parameters, "misfire_policy", SqlDbType.Int, (int)job.MisfirePolicy);
        Add(parameters, "overlap_policy", SqlDbType.Int, (int)job.OverlapPolicy);
        Add(parameters, "orphan_policy", SqlDbType.Int, (int)job.OrphanPolicy);
        Add(parameters, "allow_runtime_override", SqlDbType.Bit, job.AllowRuntimeOverride);
        Add(parameters, "payload", SqlDbType.NVarChar, job.Payload, MaxText);
        Add(parameters, "definition_hash", SqlDbType.NVarChar, job.DefinitionHash, MaxText);
        AddTime(parameters, "next_run_at", job.NextRunAt);
        Add(parameters, "max_queued_occurrences", SqlDbType.Int, job.MaxQueuedOccurrences);
        Add(parameters, "max_run_all_occurrences", SqlDbType.Int, job.MaxRunAllOccurrences);
        AddTime(parameters, "active_from", job.ActiveFrom);
        AddTime(parameters, "active_until", job.ActiveUntil);
    }

    /// <summary>Reads a job's summary from the columns <see cref="StoreSql.QueryJobs"/> selects.</summary>
    private static JobSummary ReadSummary(SqlDataReader reader) => new()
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

    /// <summary>A throttle key's settings as its row holds them; both null when it has no row.</summary>
    private readonly record struct ThrottleRow(int? ConcurrencyKeyMax, RateLimit? RateLimit);

    /// <summary>
    /// A job stored as created, or the holder of its unique key that kept it from being stored, and the time the
    /// statement created at.
    /// </summary>
    private readonly record struct StoredJob(long Id, bool IsCreated, DateTimeOffset At);

    /// <summary>
    /// A job for <see cref="StoreSql.StoreJobs"/>: the state and transition reason its caller decided, its continuation
    /// condition, its parent id, and the store id of the job it continues, whose correlation id it takes.
    /// </summary>
    private readonly record struct StoredJobPlan(
        NewJob Job, JobState State, JobTransitionReason Reason, ContinuationCondition? Condition, string? ParentId, long? Continues);

    /// <summary>An occurrence that a new one of its name may find in the way or supersede, with its job's state.</summary>
    private sealed record OpenOccurrence(long Id, RecurringOccurrenceState State, long? JobId, JobState? JobState)
    {
        /// <summary>Waiting, or started with an unfinished job: an Unroutable one holds nothing back.</summary>
        public bool IsInTheWay => State == RecurringOccurrenceState.Waiting || (JobState is { } state && state != Jobs.JobState.Unroutable);
    }
}
