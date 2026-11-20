using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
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
/// </remarks>
internal sealed class PostgreSqlJobStore : IJobStore, IAsyncDisposable, IDisposable
{
    private const int IdLength = 19;

    private readonly NpgsqlDataSource _dataSource;
    private readonly NpgsqlDataSource _migrationDataSource;
    private readonly string _schema;
    private readonly StoreSql _sql;
    private readonly long _controlsKey;
    private readonly long _limitsKey;
    private readonly ILogger _logger;
    private int _disposed;

    /// <summary>Creates the store. Does no I/O: the first call connects.</summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="options">The store's options.</param>
    /// <param name="loggerFactory">Creates the store's logger.</param>
    /// <exception cref="ArgumentException">The connection string is blank or cannot be read.</exception>
    /// <exception cref="OptionsValidationException">An option is not valid.</exception>
    public PostgreSqlJobStore(string connectionString, PostgreSqlStoreOptions options, ILoggerFactory loggerFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggerFactory);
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
        _schema = options.Schema;
        _sql = new StoreSql(_schema);
        _controlsKey = AdvisoryLockKey.Controls(_schema);
        _limitsKey = AdvisoryLockKey.ConcurrencyLimits(_schema);
        _logger = loggerFactory.CreateLogger<PostgreSqlJobStore>();
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _migrationDataSource = NpgsqlDataSource.Create(unpooled);
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand("SELECT now()");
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
        return new StoreSchema(stored, EmbeddedMigrations.ExpectedVersion, script);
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
            await using (var command = new NpgsqlCommand(migration.Render(_schema), connection, transaction))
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
    /// <remarks>None yet: notifications come with the store's LISTEN/NOTIFY support.</remarks>
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(StoreCapabilities.None);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The schema has no unique keys yet, so a job with one is refused with <see cref="NotSupportedException"/> and
    /// nothing is stored, rather than stored without the guarantee that no second active job holds its key.
    /// </remarks>
    public async Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        if (job.UniqueKey is not null)
        {
            throw new NotSupportedException(
                "This version of the PostgreSQL store does not enforce unique keys yet, so the job was not stored. Leave " +
                "EnqueueOptions.UniqueKey unset, or use the in-memory store.");
        }

        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_sql.CreateJob);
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
        Add(parameters, "node", NpgsqlDbType.Text, node);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return new JobCreation(ToJobId(reader.GetInt64(0)), JobCreationOutcome.Created);
            }
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DatetimeFieldOverflow)
        {
            // Below PostgreSQL's earliest time; the statement stored nothing.
        }

        // The statement stores the job unless the delay puts it outside the times .NET represents.
        throw new ArgumentOutOfRangeException(
            nameof(job), job.Delay, "The store's time plus the delay is not a representable time.");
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

        await using var command = _dataSource.CreateCommand(_sql.GetJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadJob(reader, 0) : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_sql.PromoteDueJobs);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The claim holds the controls lock shared, so a change of the maintenance pause or a queue's controls waits for
    /// it, and, when one of its queues has a concurrency limit, the limits lock, so two claims never both count the same
    /// slot free. The job itself is taken with <c>FOR UPDATE SKIP LOCKED</c>: a job another claim has locked is skipped.
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        var queues = claim.Queues.ToArray();
        var limits = new NpgsqlBatchCommand(_sql.TakeConcurrencyLimitsIfLimited);
        Add(limits.Parameters, "limits_key", NpgsqlDbType.Bigint, _limitsKey);
        Add(limits.Parameters, "queues", NpgsqlDbType.Array | NpgsqlDbType.Text, queues);
        var take = new NpgsqlBatchCommand(_sql.ClaimJob);
        Add(take.Parameters, "queues", NpgsqlDbType.Array | NpgsqlDbType.Text, queues);
        Add(take.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, claim.Names.ToArray());
        Add(take.Parameters, "node", NpgsqlDbType.Text, claim.Node);
        Add(take.Parameters, "lease", NpgsqlDbType.Interval, claim.LeaseDuration);
        return await ClaimAsync(limits, take, nameof(claim), claim.LeaseDuration, ct).ConfigureAwait(false);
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

        await using var command = _dataSource.CreateCommand(_sql.RenewLease);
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
    public async Task<bool> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var (keys, values) = SplitParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return false;
        }

        await using var command = _dataSource.CreateCommand(_sql.MarkJobSucceeded);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        Add(command.Parameters, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        Add(command.Parameters, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, values);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> MarkJobFailedAsync(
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
            return false;
        }

        await using var command = _dataSource.CreateCommand(_sql.MarkJobFailed);
        var p = command.Parameters;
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
        var (fits, marked) = await ReadSingleAsync(
            command, static reader => (reader.GetBoolean(0), !reader.IsDBNull(1)), ct).ConfigureAwait(false);
        return fits
            ? marked
            : throw new ArgumentOutOfRangeException(
                nameof(retryDelay), retryDelay, "The store's time plus the retry delay is not a representable time.");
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

        await using var command = _dataSource.CreateCommand(_sql.GetJobHistory);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        var history = await ReadAllAsync(command, ReadTransition, ct).ConfigureAwait(false);
        return history.Count == 0 ? null : history;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobInfo>> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_sql.RecoverExpiredLeases);
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        return await ReadAllAsync(command, static reader => ReadJob(reader, 0), ct).ConfigureAwait(false);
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

        await using var command = _dataSource.CreateCommand(_sql.ReleaseJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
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

        await using var command = _dataSource.CreateCommand(_sql.CancelJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new JobCancellation(ReadJob(reader, 1), (JobState)reader.GetInt32(22), reader.GetBoolean(0))
            : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_sql.GetCancellationRequests);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var (keys, values) = SplitParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return false;
        }

        await using var command = _dataSource.CreateCommand(_sql.MarkJobCancelled);
        var p = command.Parameters;
        Add(p, "id", NpgsqlDbType.Bigint, id);
        Add(p, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(p, "node", NpgsqlDbType.Text, node);
        Add(p, "exception_type", NpgsqlDbType.Text, failure?.ExceptionType);
        Add(p, "message", NpgsqlDbType.Text, failure?.Message);
        Add(p, "stack_trace", NpgsqlDbType.Text, failure?.StackTrace);
        Add(p, "parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        Add(p, "parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, values);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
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

        await using var command = _dataSource.CreateCommand(_sql.RecordDetachment);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "lease_token", NpgsqlDbType.Text, leaseToken);
        Add(command.Parameters, "detachment", NpgsqlDbType.Integer, (int)detachment);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    /// <remarks>The schema has no unique keys yet, so no job is refused as <see cref="JobRequeueOutcome.KeyHeld"/>.</remarks>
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

        await using var command = _dataSource.CreateCommand(_sql.RequeueJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "node", NpgsqlDbType.Text, node);
        Add(command.Parameters, "required_state", NpgsqlDbType.Integer, (int?)requiredState);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var outcome = reader.GetBoolean(0) ? JobRequeueOutcome.Requeued : JobRequeueOutcome.StateRefused;
        return new JobRequeue(ReadJob(reader, 1), (JobState)reader.GetInt32(22), outcome);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_sql.QueryDeadLetteredJobs);
        var p = command.Parameters;
        Add(p, "after", NpgsqlDbType.Text, page.After?.Value);
        Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Names?.ToArray());
        Add(p, "queue", NpgsqlDbType.Text, query.Queue);
        Add(p, "tag_index", NpgsqlDbType.Text, IJobIndex.TagIndex);
        Add(p, "tag", NpgsqlDbType.Text, query.Tag);
        Add(p, "from", NpgsqlDbType.TimestampTz, query.DeadLetteredFrom);
        Add(p, "before", NpgsqlDbType.TimestampTz, query.DeadLetteredBefore);
        Add(p, "size", NpgsqlDbType.Integer, page.Size);
        return await ReadAllAsync(command, static reader => ToJobId(reader.GetInt64(0)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Captured logs are not stored yet, so a job has none to remove.</remarks>
    public async Task<JobInfo?> DeleteJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        await using var command = _dataSource.CreateCommand(_sql.DeleteJob);
        Add(command.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(command.Parameters, "job_id", NpgsqlDbType.Text, jobId.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadJob(reader, 0) : null;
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
        await using (var command = new NpgsqlCommand(_sql.SetMaintenance, connection, transaction))
        {
            Add(command.Parameters, "maintenance_on", NpgsqlDbType.Boolean, maintenanceOn);
            changed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc/>
    public async Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand(_sql.GetProcessingControls);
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

        await using var command = _dataSource.CreateCommand(_sql.RecordHeartbeat);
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

        await using var command = _dataSource.CreateCommand(_sql.ReturnUnroutableJobs);
        Add(command.Parameters, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, heartbeat.Names.ToArray());
        Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(command.Parameters, "node", NpgsqlDbType.Text, heartbeat.Node);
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
        var mark = new NpgsqlBatchCommand(_sql.MarkUnroutableJobs);
        Add(mark.Parameters, "unroutable_after", NpgsqlDbType.Interval, unroutableAfter);
        Add(mark.Parameters, "node_lost_after", NpgsqlDbType.Interval, nodeLostAfter);
        Add(mark.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
        Add(mark.Parameters, "node", NpgsqlDbType.Text, node);
        batch.BatchCommands.Add(new NpgsqlBatchCommand(_sql.LockNodesAgainstHeartbeats));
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
    public async Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand(_sql.GetNodes);
        return await ReadAllAsync(
            command,
            static reader =>
            {
                var recurring = ReadStringMap(reader.GetString(2));
                return new NodeRecord
                {
                    Node = reader.GetString(0),
                    Names = reader.GetFieldValue<string[]>(1).ToFrozenSet(StringComparer.Ordinal),
                    RecurringJobs = recurring.Count == 0 ? ReadOnlyDictionary<string, string>.Empty : recurring,
                    LastHeartbeatAt = reader.GetFieldValue<DateTimeOffset>(3),
                };
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand(_sql.GetSchedulingLag);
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

        await using var command = new NpgsqlCommand(_sql.GetRecurringJobs, connection);
        return await ReadAllAsync(command, ReadRecurringJob, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(_sql.AddRecurringJob);
        AddRecurringJob(command.Parameters, job);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The schema has no occurrences yet, so every call is refused with <see cref="NotSupportedException"/> and changes
    /// nothing, rather than enqueue a job no overlap policy decided.
    /// </remarks>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        JobTransition.RequireNode(node, nameof(node));
        throw new NotSupportedException(
            $"This version of the PostgreSQL store does not keep recurring occurrences yet, so the recurring job " +
            $"\"{occurrence.RecurringJobName}\" was not triggered and nothing was changed. Use the in-memory store to trigger recurring jobs.");
    }

    /// <inheritdoc/>
    /// <remarks>The schema has no occurrences yet, so none is waiting and none starts.</remarks>
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<OccurrenceDecision>>([]);
    }

    /// <inheritdoc/>
    /// <remarks>The schema has no occurrences yet, so the list is always empty.</remarks>
    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<RecurringOccurrence>>([]);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction of two statements: the first locks the expired jobs with <c>FOR UPDATE SKIP LOCKED</c>, so a job
    /// another session holds, such as one being requeued, claimed or removed by another node, is left for a later call;
    /// the second removes those still expired by what is committed once they are locked. The jobs go in ascending id
    /// order. The schema has no batches and captured logs yet, so no job is held by a batch and none has logs to remove.
    /// </remarks>
    public async Task<IReadOnlyList<JobInfo>> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        IReadOnlyList<long> locked;
        await using (var command = new NpgsqlCommand(_sql.LockExpiredJobs, connection, transaction))
        {
            AddRetentions(command.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
            Add(command.Parameters, "max_count", NpgsqlDbType.Integer, maxCount);
            locked = await ReadAllAsync(command, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
        }

        IReadOnlyList<JobInfo> removed = [];
        if (locked.Count > 0)
        {
            await using var command = new NpgsqlCommand(_sql.RemoveExpiredJobs, connection, transaction);
            AddRetentions(command.Parameters, succeededRetention, cancelledRetention, deadLetteredRetention);
            Add(command.Parameters, "ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, locked.ToArray());
            removed = await ReadAllAsync(command, static reader => ReadJob(reader, 0), ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return removed;

        static void AddRetentions(NpgsqlParameterCollection parameters, TimeSpan succeeded, TimeSpan cancelled, TimeSpan deadLettered)
        {
            Add(parameters, "succeeded_retention", NpgsqlDbType.Interval, succeeded);
            Add(parameters, "cancelled_retention", NpgsqlDbType.Interval, cancelled);
            Add(parameters, "dead_lettered_retention", NpgsqlDbType.Interval, deadLettered);
        }
    }

    /// <inheritdoc/>
    /// <remarks>The schema has no occurrences yet, so no outcome is ever recorded.</remarks>
    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<RecurringJobOutcome?>(null);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The schema has no occurrences yet, so no job is ever found due and no node triggers on this store, rather than
    /// fail every trigger's write.
    /// </remarks>
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement, conditional on the version read and on the database's <c>now()</c> being earlier than
    /// <see cref="RecurringJobWrite.LandsBefore"/>. The schema has no occurrences and no miss records yet, so a trigger is
    /// refused with <see cref="NotSupportedException"/> and changes nothing, and any other write lands without a record
    /// of the instants it missed.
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

        if (write.IsTrigger)
        {
            throw new NotSupportedException(
                $"This version of the PostgreSQL store does not keep recurring occurrences yet, so the recurring job " +
                $"\"{write.Read.Name}\" was not triggered and nothing was changed. Use the in-memory store to trigger recurring jobs.");
        }

        ct.ThrowIfCancellationRequested();

        await using var command = _dataSource.CreateCommand(replacement is null ? _sql.RemoveRecurringJob : _sql.ReplaceRecurringJob);
        if (replacement is null)
        {
            Add(command.Parameters, "name", NpgsqlDbType.Text, write.Read.Name);
        }
        else
        {
            AddRecurringJob(command.Parameters, replacement);
        }

        Add(command.Parameters, "read_version", NpgsqlDbType.Bigint, write.Read.Version);
        Add(command.Parameters, "lands_before", NpgsqlDbType.TimestampTz, write.LandsBefore);
        if (replacement is null)
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1 ? new RecurringJobWriteResult(null, [], null) : null;
        }

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long version
            ? new RecurringJobWriteResult(replacement with { NextRunAt = replacement.NextRunAt?.ToUniversalTime(), Version = version }, [], null)
            : null;
    }

    /// <inheritdoc/>
    /// <remarks>The schema has no miss records yet, so the list is always empty.</remarks>
    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<RecurringMiss>>([]);
    }

    /// <inheritdoc/>
    /// <remarks>The schema has no miss records yet, so none is ever removed.</remarks>
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(0);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// As <see cref="ClaimJobAsync"/>, the claim holds the controls lock shared, and the limits lock when the job's
    /// queue has a concurrency limit. A job another session has locked, to claim, cancel, requeue or delete it, is not
    /// waited for: the call claims nothing.
    /// </remarks>
    public async Task<ClaimedJob?> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();
        if (!TryParseId(jobId, out var id))
        {
            return null;
        }

        var limits = new NpgsqlBatchCommand(_sql.TakeConcurrencyLimitsIfLimitedForJob);
        Add(limits.Parameters, "limits_key", NpgsqlDbType.Bigint, _limitsKey);
        Add(limits.Parameters, "id", NpgsqlDbType.Bigint, id);
        var take = new NpgsqlBatchCommand(_sql.ClaimJobById);
        Add(take.Parameters, "id", NpgsqlDbType.Bigint, id);
        Add(take.Parameters, "node", NpgsqlDbType.Text, node);
        Add(take.Parameters, "lease", NpgsqlDbType.Interval, leaseDuration);
        return await ClaimAsync(limits, take, nameof(leaseDuration), leaseDuration, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = _dataSource.CreateCommand(_sql.GetQueueDepths);
        var depths = await ReadAllAsync(command, static reader => (Queue: reader.GetString(0), Count: reader.GetInt64(1)), ct).ConfigureAwait(false);
        return depths.ToDictionary(depth => depth.Queue, depth => depth.Count, StringComparer.Ordinal);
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

        await using var command = _dataSource.CreateCommand(_sql.QueryIndex);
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

        await using var command = _dataSource.CreateCommand(_sql.CountIndex);
        Add(command.Parameters, "index_name", NpgsqlDbType.Text, index);
        Add(command.Parameters, "value", NpgsqlDbType.Text, value);
        return await ReadSingleAsync(command, static reader => reader.GetInt64(0), ct).ConfigureAwait(false);
    }

    /// <summary>Closes the store's connections. Every call after the first does nothing.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _dataSource.DisposeAsync().ConfigureAwait(false);
        await _migrationDataSource.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the store's connections. Every call after the first does nothing.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _dataSource.Dispose();
        _migrationDataSource.Dispose();
    }

    /// <summary>Waits for the migration lock, logging once when another session holds it.</summary>
    private async Task TakeMigrationLockAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var key = AdvisoryLockKey.Migration(_schema);
        await using (var attempt = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection))
        {
            Add(attempt.Parameters, "key", NpgsqlDbType.Bigint, key);
            if (await ReadSingleAsync(attempt, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false))
            {
                return;
            }
        }

        PostgreSqlLog.MigrationLockWaiting(_logger, _schema);
        await using var wait = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection);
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

        await using var command = new NpgsqlCommand(_sql.StoredVersion, connection);
        return await ReadSingleAsync(command, static reader => reader.GetInt32(0), ct).ConfigureAwait(false);
    }

    // to_regclass answers null for a missing table, so an empty database leaves no error in the server's log.
    private static async Task<bool> TableExistsAsync(NpgsqlConnection connection, string table, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection);
        Add(command.Parameters, "table", NpgsqlDbType.Text, table);
        return await ReadSingleAsync(command, static reader => reader.GetBoolean(0), ct).ConfigureAwait(false);
    }

    private async Task TakeControlsExclusiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(_sql.TakeControlsExclusive, connection, transaction);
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
        await using (var read = new NpgsqlCommand(_sql.GetQueue, connection, transaction))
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
        await using (var write = new NpgsqlCommand(keep ? _sql.UpsertQueue : _sql.DeleteQueue, connection, transaction))
        {
            Add(write.Parameters, "name", NpgsqlDbType.Text, queue);
            if (keep)
            {
                Add(write.Parameters, "is_paused", NpgsqlDbType.Boolean, isPaused);
                Add(write.Parameters, "concurrency_limit", NpgsqlDbType.Integer, limit);
            }

            await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ChangeIndexAsync(string sql, JobId jobId, string index, string value, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(sql);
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
        Version = reader.GetInt64(15),
    };

    /// <exception cref="NotSupportedException">
    /// The job lets more than one occurrence wait, or RunAll create more than one, which the schema cannot keep yet.
    /// </exception>
    private static void AddRecurringJob(NpgsqlParameterCollection parameters, RecurringJobRecord job)
    {
        if (job.MaxQueuedOccurrences != 1)
        {
            throw new NotSupportedException(
                $"This version of the PostgreSQL store cannot keep a MaxQueuedOccurrences other than 1 yet, so the recurring job " +
                $"\"{job.Name}\" was not stored or changed. Leave MaxQueuedOccurrences at 1, or use the in-memory store.");
        }

        if (job.MaxRunAllOccurrences != 1)
        {
            throw new NotSupportedException(
                $"This version of the PostgreSQL store cannot keep a MaxRunAllOccurrences other than 1 yet, so the recurring job " +
                $"\"{job.Name}\" was not stored or changed. Leave MaxRunAllOccurrences at 1, or use the in-memory store.");
        }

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
    }

    private static void Add(NpgsqlParameterCollection parameters, string name, NpgsqlDbType type, object? value) =>
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });

    private static string? ReadText(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? ReadTime(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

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
    /// <paramref name="take"/>, whose one row says whether the lease fits and holds the claimed job or nulls.
    /// </summary>
    private async Task<ClaimedJob?> ClaimAsync(
        NpgsqlBatchCommand limits, NpgsqlBatchCommand take, string leaseParamName, TimeSpan leaseDuration, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection, transaction);

        var controls = new NpgsqlBatchCommand(_sql.TakeControlsShared);
        Add(controls.Parameters, "controls_key", NpgsqlDbType.Bigint, _controlsKey);
        batch.BatchCommands.Add(controls);
        batch.BatchCommands.Add(limits);
        batch.BatchCommands.Add(take);

        ClaimedJob? claimed = null;
        await using (var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            // The two lock statements' results come first.
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            if (!reader.GetBoolean(0))
            {
                throw LeasePastLatestTime(leaseParamName, leaseDuration);
            }

            if (!reader.IsDBNull(1))
            {
                claimed = new ClaimedJob(ReadJob(reader, 1), reader.GetString(21), reader.GetFieldValue<TimeSpan>(22));
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return claimed;
    }

    private static bool TryParseId(JobId jobId, out long id)
    {
        id = 0;
        return jobId.Value.Length == IdLength
            && long.TryParse(jobId.Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    private static JobId ToJobId(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));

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

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }
}
