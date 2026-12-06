using System.Data;
using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// The SQL Server store under the conformance suite, on a database of its own with the schema migrated. The database
/// decides every time with SYSUTCDATETIME(), so time passes by moving every stored time of the schema back, and the
/// writes no store member makes are SQL.
/// </summary>
/// <remarks>
/// <para>
/// This file uses only Bellhop.SqlServer's public API, SqlClient and a connection string, so every store is created as an
/// application creates it, with <c>UseSqlServer</c>, each by a service provider of its own.
/// </para>
/// <para>
/// The store keeps datetime2(7), one tick, so <see cref="ConformanceStore.TimeResolution"/> keeps its default. Time is not
/// frozen (<see cref="ConformanceStore.FreezeTimeAsync"/> keeps its default): PostgreSQL's adapter replaces now() for its
/// own sessions, but SYSUTCDATETIME() is built in and cannot be replaced for some sessions. The container's clock moves
/// in ticks of about 4 ms and steps back 12 to 20 ms about every 30 s, in every session at once, so the adapter declares
/// <see cref="_stepBack"/> as its <see cref="ConformanceStore.ClockStepBack"/>.
/// </para>
/// </remarks>
internal sealed partial class SqlServerConformanceStore : ConformanceStore
{
    /// <summary>
    /// How far SYSUTCDATETIME() may step back between two calls, with room to spare: the clock checks allow it, and every
    /// pass moves the stored times back this much more than asked. It sets how precisely this store's promotion checks
    /// judge a reported next-due time, a second either way, far above the 20 ms seen but below the 10 s between their jobs.
    /// </summary>
    private static readonly TimeSpan _stepBack = TimeSpan.FromSeconds(1);

    private readonly string _connectionString;
    private readonly IAsyncDisposable _database;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly Action<BellhopBuilder>? _configure;
    private readonly ServiceProvider _services;
    private readonly IJobStore _store;
    private readonly List<ServiceProvider> _opened = [];
    private readonly List<SqlConnection> _connections = [];
    private readonly Dictionary<string, IJobStore> _namespaces = new(StringComparer.Ordinal);

    private SqlServerConformanceStore(
        string connectionString,
        IAsyncDisposable database,
        ILoggerFactory? loggerFactory,
        Action<BellhopBuilder>? configure,
        ServiceProvider services)
    {
        _connectionString = connectionString;
        _database = database;
        _loggerFactory = loggerFactory;
        _configure = configure;
        _services = services;
        _store = services.GetRequiredService<IJobStore>();
    }

    /// <inheritdoc/>
    public override IJobStore Store => _store;

    /// <inheritdoc/>
    public override TimeSpan ClockStepBack => _stepBack;

    /// <summary>Migrates the store's schema in an empty database and puts the store on it.</summary>
    /// <param name="connectionString">The empty database's connection string.</param>
    /// <param name="database">Drops the database; disposed last, also when the migration fails.</param>
    /// <param name="loggerFactory">Gives the stores their loggers, for what they log; none when null.</param>
    /// <param name="configure">Adds to the Bellhop configuration of every store the adapter creates, such as Redis notifications.</param>
    /// <param name="ct">Cancels the migration.</param>
    public static async Task<SqlServerConformanceStore> CreateAsync(
        string connectionString, IAsyncDisposable database, ILoggerFactory? loggerFactory, Action<BellhopBuilder>? configure, CancellationToken ct)
    {
        var services = Services(connectionString, loggerFactory, StoreNamespace.Default, configure);
        try
        {
            await services.GetRequiredService<IJobStore>().MigrateAsync(ct);
        }
        catch
        {
            await services.DisposeAsync();
            await database.DisposeAsync();
            throw;
        }

        return new SqlServerConformanceStore(connectionString, database, loggerFactory, configure, services);
    }

    /// <summary>
    /// Every job of the default schema's default namespace, in the order they were created, read through
    /// <paramref name="store"/> a few at a time: the suite reads every job back after each step of its random runs, and
    /// after calls of thousands of jobs.
    /// </summary>
    /// <param name="connection">An open session on the store's database, for the jobs' ids.</param>
    /// <param name="store">Reads each job; bound to the default namespace.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<IReadOnlyList<JobInfo>> AllJobsAsync(SqlConnection connection, IJobStore store, CancellationToken ct)
    {
        var ids = new List<long>();
        await using (var command = new SqlCommand("SELECT id FROM bellhop.jobs WHERE namespace = @namespace ORDER BY id", connection))
        {
            command.Parameters.Add(new SqlParameter("@namespace", SqlDbType.NVarChar, 32) { Value = StoreNamespace.Default });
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

    // A store of its own, with its own connection pool, as a node of that namespace opens one: Bellhop.SqlServer binds no
    // other namespace over a store's connections publicly. One per namespace.
    public override Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.Equals(namespaceName, StoreNamespace.Default, StringComparison.Ordinal))
        {
            return Task.FromResult(Store);
        }

        lock (_namespaces)
        {
            if (!_namespaces.TryGetValue(namespaceName, out var store))
            {
                store = Open(namespaceName);
                _namespaces.Add(namespaceName, store);
            }

            return Task.FromResult(store);
        }
    }

    // A store of its own, as each node has, so racing callers use separate stores. SqlClient pools connections by
    // connection string, so the stores share one pool, which holds a hundred connections by default.
    public override Task<IJobStore> OpenNodeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Open(StoreNamespace.Default));
    }

    // A connection of its own, as an application's: the suite disposes the transaction, this instance the connection.
    public override async Task<DbTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(_connectionString);
        lock (_connections)
        {
            _connections.Add(connection);
        }

        await connection.OpenAsync(ct);
        return await connection.BeginTransactionAsync(ct);
    }

    // Each table's datetime2 columns in one UPDATE, built from the catalog so a column a later migration adds moves too.
    // Every row's rowversion moves with it, as on any update of the row.
    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct) =>
        ExecuteAsync(
            """
            DECLARE @moves nvarchar(max);
            SELECT @moves = STRING_AGG(CAST(N'UPDATE bellhop.' + QUOTENAME(t.name) + N' SET ' + c.moves AS nvarchar(max)), N'; ')
            FROM sys.tables t
            CROSS APPLY (
                SELECT STRING_AGG(
                    CAST(QUOTENAME(c.name) + N' = DATEADD(nanosecond, -@nanoseconds, DATEADD(second, -@seconds, ' + QUOTENAME(c.name) + N'))' AS nvarchar(max)),
                    N', ') AS moves
                FROM sys.columns c
                WHERE c.object_id = t.object_id AND c.user_type_id = TYPE_ID(N'datetime2') AND c.is_computed = 0
            ) c
            WHERE t.schema_id = SCHEMA_ID(N'bellhop') AND c.moves IS NOT NULL;
            EXEC sp_executesql @moves, N'@seconds int, @nanoseconds int', @seconds, @nanoseconds;
            """,
            ct,
            By(time));

    // Only the job's lease moves back: passing time would move every stored time, and the checks compare some of them,
    // such as a log line's or a batch's, with what they read before.
    public override async Task ExpireLeaseAsync(JobId id, CancellationToken ct)
    {
        var job = await Store.GetJobAsync(id, ct) ?? throw new InvalidOperationException($"The store has no job {id}.");
        var expires = job.LeaseExpiresAt ?? throw new InvalidOperationException($"Job {id} holds no lease.");
        var now = await Store.GetUtcNowAsync(ct);
        if (now <= expires)
        {
            await ExecuteAsync($"UPDATE bellhop.jobs SET lease_expires_at = {Back("lease_expires_at")} WHERE id = @id", ct, [Id(id), .. By(expires - now)]);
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
            await ExecuteAsync(
                $"""
                UPDATE bellhop.job_transitions SET at = {Back("at")} WHERE job_id = @id;
                UPDATE bellhop.jobs SET created_at = {Back("created_at")} WHERE id = @id;
                """,
                ct,
                [Id(id), .. By(old - now)]);
        }
    }

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct) =>
        UpdateJobAsync(id, FormattableString.Invariant($"state = {(int)state}"), ct);

    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct) =>
        UpdateJobAsync(
            id,
            "created_at = @createdAt",
            ct,
            new SqlParameter("@createdAt", SqlDbType.DateTime2) { Scale = 7, Value = new DateTime(createdAt.UtcTicks, DateTimeKind.Utc) });

    public override async Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct)
    {
        var removed = await ScalarAsync<int>(
            "DELETE FROM bellhop.recurring_occurrences WHERE namespace = N'default' AND name = @name; SELECT @@ROWCOUNT;",
            ct,
            new SqlParameter("@name", SqlDbType.NVarChar, 200) { Value = recurringName });
        if (removed == 0)
        {
            throw new InvalidOperationException($"The recurring job {recurringName} has no occurrences.");
        }
    }

    /// <summary>
    /// Takes the database's last rowversion, which every write so far committed is at or below, and waits until no
    /// transaction that wrote at or below it is still open: an evaluation reads only rows below MIN_ACTIVE_ROWVERSION(),
    /// so its horizon is then past every row those writes inserted or changed. Rowversions are per database, so only this
    /// test's sessions hold it back.
    /// </summary>
    public override async Task SettleAsync(CancellationToken ct)
    {
        var after = await ScalarAsync<long>("SELECT CAST(@@DBTS AS bigint)", ct);
        await Polling.UntilAsync(
            async () => await ScalarAsync<long>("SELECT CAST(MIN_ACTIVE_ROWVERSION() AS bigint)", ct) > after,
            $"every transaction that wrote rowversion {after} or below has ended");
    }

    public override async Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);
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
            bellhop.UseSqlServer(connectionString).Configure(options => options.Namespace = namespaceName);
            configure?.Invoke(bellhop);
        });
        return services.BuildServiceProvider();
    }

    // A column moved back by @seconds and @nanoseconds: DATEADD takes an int, which holds no long span in a finer unit.
    private static string Back(string column) => $"DATEADD(nanosecond, -@nanoseconds, DATEADD(second, -@seconds, {column}))";

    // StepBack more than asked, as SYSUTCDATETIME() can step back between two statements.
    private static SqlParameter[] By(TimeSpan time)
    {
        var ticks = (time + _stepBack).Ticks;
        return
        [
            new SqlParameter("@seconds", SqlDbType.Int) { Value = checked((int)(ticks / TimeSpan.TicksPerSecond)) },
            new SqlParameter("@nanoseconds", SqlDbType.Int) { Value = (int)(ticks % TimeSpan.TicksPerSecond * TimeSpan.NanosecondsPerTick) },
        ];
    }

    private static SqlParameter Id(JobId id) => new("@id", SqlDbType.BigInt) { Value = long.Parse(id.Value, CultureInfo.InvariantCulture) };

    private IJobStore Open(string namespaceName)
    {
        var services = Services(_connectionString, _loggerFactory, namespaceName, _configure);
        lock (_opened)
        {
            _opened.Add(services);
        }

        return services.GetRequiredService<IJobStore>();
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return (T)(await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException($"\"{sql}\" returned no row."));
    }

    private async Task UpdateJobAsync(JobId id, string set, CancellationToken ct, params SqlParameter[] parameters)
    {
        var updated = await ScalarAsync<int>($"UPDATE bellhop.jobs SET {set} WHERE id = @id; SELECT @@ROWCOUNT;", ct, [Id(id), .. parameters]);
        if (updated == 0)
        {
            throw new InvalidOperationException($"The store has no job {id}.");
        }
    }
}
