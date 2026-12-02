using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL store under the conformance suite, on a database of its own with the schema migrated. The database
/// decides every time with now(), so time passes by moving every stored time of the schema back, and the writes no store
/// member makes are SQL.
/// </summary>
/// <remarks>
/// This file uses only Bellhop.PostgreSql's public API, Npgsql and a connection string: the acceptance run compiles it,
/// with <see cref="FrozenNow"/>'s and <see cref="Polling"/>'s files, into an app built against the packed packages. So
/// every store is created as an application creates it, with <c>UsePostgres</c>, each by a service provider of its own.
/// </remarks>
internal sealed partial class PostgresConformanceStore : ConformanceStore
{
    private readonly string _connectionString;
    private readonly IAsyncDisposable _database;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly Action<BellhopBuilder>? _configure;
    private readonly NpgsqlDataSource _sql;
    private readonly ServiceProvider _services;
    private readonly IJobStore _store;
    private readonly List<ServiceProvider> _opened = [];
    private readonly List<NpgsqlConnection> _connections = [];
    private readonly Dictionary<string, IJobStore> _namespaces = new(StringComparer.Ordinal);
    private FrozenNow? _frozen;
    private IJobStore? _frozenStore;

    private PostgresConformanceStore(
        string connectionString,
        IAsyncDisposable database,
        ILoggerFactory? loggerFactory,
        Action<BellhopBuilder>? configure,
        NpgsqlDataSource sql,
        ServiceProvider services)
    {
        _connectionString = connectionString;
        _database = database;
        _loggerFactory = loggerFactory;
        _configure = configure;
        _sql = sql;
        _services = services;
        _store = services.GetRequiredService<IJobStore>();
    }

    /// <inheritdoc/>
    public override IJobStore Store => _frozenStore ?? _store;

    /// <inheritdoc/>
    public override TimeSpan TimeResolution => TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond);

    /// <summary>Migrates the store's schema in an empty database and puts the store on it.</summary>
    /// <param name="connectionString">The empty database's connection string.</param>
    /// <param name="database">Drops the database; disposed last, also when the migration fails.</param>
    /// <param name="loggerFactory">Gives the stores their loggers, for what they log; none when null.</param>
    /// <param name="ct">Cancels the migration.</param>
    public static Task<PostgresConformanceStore> CreateAsync(
        string connectionString, IAsyncDisposable database, ILoggerFactory? loggerFactory, CancellationToken ct) =>
        CreateAsync(connectionString, database, loggerFactory, migrate: true, ct);

    /// <summary>Puts the store on a database, migrating its schema first when <paramref name="migrate"/> is true.</summary>
    /// <param name="connectionString">The database's connection string.</param>
    /// <param name="database">Drops the database; disposed last, also when the migration fails.</param>
    /// <param name="loggerFactory">Gives the stores their loggers, for what they log; none when null.</param>
    /// <param name="migrate">
    /// False for a database that already holds a schema, such as a copy of one a node of an earlier release created: the
    /// store then runs on it as it is, as a node with AutoMigrate off does.
    /// </param>
    /// <param name="ct">Cancels the migration.</param>
    public static Task<PostgresConformanceStore> CreateAsync(
        string connectionString, IAsyncDisposable database, ILoggerFactory? loggerFactory, bool migrate, CancellationToken ct) =>
        CreateAsync(connectionString, database, loggerFactory, migrate, configure: null, ct);

    /// <summary>
    /// As <see cref="CreateAsync(string, IAsyncDisposable, ILoggerFactory?, bool, CancellationToken)"/>, with
    /// <paramref name="configure"/> adding to the Bellhop configuration of every store the adapter creates, such as
    /// Redis notifications.
    /// </summary>
    public static async Task<PostgresConformanceStore> CreateAsync(
        string connectionString,
        IAsyncDisposable database,
        ILoggerFactory? loggerFactory,
        bool migrate,
        Action<BellhopBuilder>? configure,
        CancellationToken ct)
    {
        var services = Services(connectionString, loggerFactory, StoreNamespace.Default, configure);
        var sql = NpgsqlDataSource.Create(connectionString);
        try
        {
            if (migrate)
            {
                await services.GetRequiredService<IJobStore>().MigrateAsync(ct);
            }
        }
        catch
        {
            await services.DisposeAsync();
            await sql.DisposeAsync();
            await database.DisposeAsync();
            throw;
        }

        return new PostgresConformanceStore(connectionString, database, loggerFactory, configure, sql, services);
    }

    /// <summary>
    /// Every job of the default schema's default namespace, in the order they were created, read through
    /// <paramref name="store"/> a few at a time: the suite reads every job back after each step of its random runs, and
    /// after calls of thousands of jobs.
    /// </summary>
    /// <param name="connection">An open session on the store's database, for the jobs' ids.</param>
    /// <param name="store">Reads each job; bound to the default namespace.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<IReadOnlyList<JobInfo>> AllJobsAsync(NpgsqlConnection connection, IJobStore store, CancellationToken ct)
    {
        var ids = new List<long>();
        await using (var command = new NpgsqlCommand("SELECT id FROM bellhop.jobs WHERE namespace = @namespace ORDER BY id", connection))
        {
            command.Parameters.AddWithValue("namespace", StoreNamespace.Default);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        var jobs = new JobInfo[ids.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, ids.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => jobs[i] = (await store.GetJobAsync(new JobId(ids[i].ToString("D19", CultureInfo.InvariantCulture)), token))!);

        return jobs;
    }

    // A store of its own, with its own connections and listener, as a node of that namespace opens one: Bellhop.PostgreSql
    // binds no other namespace over a store's connections publicly. One per namespace and clock.
    public override Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.Equals(namespaceName, StoreNamespace.Default, StringComparison.Ordinal))
        {
            return Task.FromResult(Store);
        }

        var key = $"{_frozen is not null}:{namespaceName}";
        lock (_namespaces)
        {
            if (!_namespaces.TryGetValue(key, out var store))
            {
                store = Open(_frozen?.ConnectionString ?? _connectionString, _frozen is null ? _loggerFactory : null, namespaceName);
                _namespaces.Add(key, store);
            }

            return Task.FromResult(store);
        }
    }

    // A pool of its own, as each node has, so racing callers use separate connections and stores.
    public override Task<IJobStore> OpenNodeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_frozen is null
            ? Open(_connectionString, _loggerFactory, StoreNamespace.Default)
            : Open(_frozen.ConnectionString, null, StoreNamespace.Default));
    }

    // A connection of its own, as an application's: the suite disposes the transaction, this instance the connection.
    public override async Task<DbTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        var connection = await _sql.OpenConnectionAsync(ct);
        lock (_connections)
        {
            _connections.Add(connection);
        }

        return await connection.BeginTransactionAsync(ct);
    }

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct) =>
        ExecuteAsync(
            $$"""
            DO $$
            DECLARE t record;
            BEGIN
                FOR t IN
                    SELECT table_name, string_agg(format('%I = %I - interval %L', column_name, column_name, '{{Microseconds(time)}} microseconds'), ', ') AS moves
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND data_type = 'timestamp with time zone'
                    GROUP BY table_name
                LOOP
                    EXECUTE format('UPDATE bellhop.%I SET %s', t.table_name, t.moves);
                END LOOP;
            END
            $$
            """,
            ct);

    // The Docker VM's clock can step back a few milliseconds between two statements, so a store whose now() is frozen
    // takes over; passing time still moves the stored times back.
    public override async Task FreezeTimeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_frozen is null)
        {
            _frozen = await FrozenNow.InstallAsync(_connectionString, ct);
            _frozenStore = Open(_frozen.ConnectionString, null, StoreNamespace.Default);
        }
    }

    // Only the job's lease moves back: passing time would move every stored time, and the checks compare some of them,
    // such as a log line's or a batch's, with what they read before.
    public override async Task ExpireLeaseAsync(JobId id, CancellationToken ct)
    {
        var job = await Store.GetJobAsync(id, ct) ?? throw new InvalidOperationException($"The store has no job {id}.");
        var expires = job.LeaseExpiresAt ?? throw new InvalidOperationException($"Job {id} holds no lease.");
        var now = await Store.GetUtcNowAsync(ct);
        if (now <= expires)
        {
            await ExecuteAsync($"UPDATE bellhop.jobs SET lease_expires_at = lease_expires_at - {Interval(expires - now)} WHERE id = @id", ct, Id(id));
        }
    }

    // Only the job's transitions and creation time move back, for the reason ExpireLeaseAsync gives: retention reads the
    // latest transition's time, or the creation time of a job with none.
    public override async Task AgeAsync(JobId id, TimeSpan age, CancellationToken ct)
    {
        var history = await Store.GetJobHistoryAsync(id, ct) ?? throw new InvalidOperationException($"The store has no job {id}.");
        if (history.Count == 0)
        {
            throw new InvalidOperationException($"Job {id} has no transition to age.");
        }

        var now = await Store.GetUtcNowAsync(ct);
        var old = history[^1].At + age;
        if (now < old)
        {
            var by = Interval(old - now);
            await ExecuteAsync(
                $"""
                UPDATE bellhop.job_transitions SET at = at - {by} WHERE job_id = @id;
                UPDATE bellhop.jobs SET created_at = created_at - {by} WHERE id = @id;
                """,
                ct,
                Id(id));
        }
    }

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct) =>
        UpdateJobAsync(id, FormattableString.Invariant($"state = {(int)state}"), ct);

    // Cut to the microsecond the column keeps, as the suite's TimeResolution says, rather than leaving the rounding to Npgsql.
    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct) =>
        UpdateJobAsync(
            id,
            "created_at = @createdAt",
            ct,
            new NpgsqlParameter("createdAt", new DateTimeOffset(createdAt.UtcTicks - (createdAt.UtcTicks % TimeSpan.TicksPerMicrosecond), TimeSpan.Zero)));

    public override async Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct)
    {
        var removed = await ScalarAsync<long>(
            "WITH removed AS (DELETE FROM bellhop.recurring_occurrences WHERE namespace = 'default' AND name = @name RETURNING 1) SELECT count(*) FROM removed",
            ct,
            new NpgsqlParameter("name", recurringName));
        if (removed == 0)
        {
            throw new InvalidOperationException($"The recurring job {recurringName} has no occurrences.");
        }
    }

    /// <summary>
    /// Takes a transaction id after every write so far committed, and waits until no transaction at or below it runs: an
    /// evaluation reads only below the snapshot's xmin, which every session on the server holds back, the other tests'
    /// included, so its horizon is then past every row those writes inserted.
    /// </summary>
    public override async Task SettleAsync(CancellationToken ct)
    {
        var after = await ScalarAsync<long>("SELECT txid_current()", ct);
        await Polling.UntilAsync(
            async () => await ScalarAsync<long>("SELECT txid_snapshot_xmin(txid_current_snapshot())", ct) > after,
            $"every transaction up to {after} on the server has ended");
    }

    public override async Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        await using var connection = await _sql.OpenConnectionAsync(ct);
        return await AllJobsAsync(connection, Store, ct);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        // The database is dropped also when releasing what used it fails, or each failing test would leave one behind.
        try
        {
            foreach (var connection in _connections)
            {
                await connection.DisposeAsync();
            }

            // Each provider disposes the store it created.
            foreach (var services in _opened)
            {
                await services.DisposeAsync();
            }

            await _services.DisposeAsync();
            await _sql.DisposeAsync();
        }
        finally
        {
            await _database.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    private static ServiceProvider Services(
        string connectionString, ILoggerFactory? loggerFactory, string namespaceName, Action<BellhopBuilder>? configure)
    {
        var services = new ServiceCollection();
        if (loggerFactory is not null)
        {
            services.AddSingleton(loggerFactory);
        }

        services.AddBellhop(bellhop =>
        {
            bellhop.UsePostgres(connectionString).Configure(options => options.Namespace = namespaceName);
            configure?.Invoke(bellhop);
        });
        return services.BuildServiceProvider();
    }

    // A second more than asked, as now() can step back a little between two statements.
    private static string Microseconds(TimeSpan time) =>
        ((time + TimeSpan.FromSeconds(1)).Ticks / TimeSpan.TicksPerMicrosecond).ToString(CultureInfo.InvariantCulture);

    private static string Interval(TimeSpan time) => $"interval '{Microseconds(time)} microseconds'";

    private static NpgsqlParameter Id(JobId id) => new("id", long.Parse(id.Value, CultureInfo.InvariantCulture));

    private IJobStore Open(string connectionString, ILoggerFactory? loggerFactory, string namespaceName)
    {
        var services = Services(connectionString, loggerFactory, namespaceName, _configure);
        lock (_opened)
        {
            _opened.Add(services);
        }

        return services.GetRequiredService<IJobStore>();
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var command = _sql.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var command = _sql.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        return (T)(await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException($"\"{sql}\" returned no row."));
    }

    private async Task UpdateJobAsync(JobId id, string set, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        var updated = await ScalarAsync<long>(
            $"WITH updated AS (UPDATE bellhop.jobs SET {set} WHERE id = @id RETURNING 1) SELECT count(*) FROM updated",
            ct,
            [Id(id), .. parameters]);
        if (updated == 0)
        {
            throw new InvalidOperationException($"The store has no job {id}.");
        }
    }
}
