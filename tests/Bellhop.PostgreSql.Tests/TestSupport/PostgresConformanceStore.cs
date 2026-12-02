using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL store under the conformance suite, on a database of its own with the schema migrated. The database
/// decides every time with now(), so time passes by moving every stored time of the schema back, and the writes no store
/// member makes are SQL.
/// </summary>
internal sealed class PostgresConformanceStore : ConformanceStore
{
    private readonly PostgreSqlJobStore _store;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly List<PostgreSqlJobStore> _opened = [];
    private readonly List<NpgsqlConnection> _connections = [];
    private FrozenNow? _frozen;
    private PostgreSqlJobStore? _frozenStore;

    private PostgresConformanceStore(TestDatabase db, PostgreSqlJobStore store, ILoggerFactory? loggerFactory)
    {
        Db = db;
        _store = store;
        _loggerFactory = loggerFactory;
    }

    /// <summary>The store's database, for what a test writes or reads by SQL.</summary>
    public TestDatabase Db { get; }

    /// <inheritdoc/>
    public override PostgreSqlJobStore Store => _frozenStore ?? _store;

    /// <inheritdoc/>
    public override TimeSpan TimeResolution => TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond);

    /// <summary>Creates a database of its own on <paramref name="server"/> and migrates the store's schema in it.</summary>
    /// <param name="server">The suite's server.</param>
    /// <param name="loggerFactory">Gives the stores their loggers, for what they log; none when null.</param>
    public static async Task<PostgresConformanceStore> CreateAsync(PostgresServer server, ILoggerFactory? loggerFactory = null)
    {
        var db = await server.CreateDatabaseAsync();
        var store = db.CreateStore(loggerFactory: loggerFactory);
        try
        {
            await store.MigrateAsync(TestContext.Current.CancellationToken);
        }
        catch
        {
            await store.DisposeAsync();
            await db.DisposeAsync();
            throw;
        }

        return new PostgresConformanceStore(db, store, loggerFactory);
    }

    // A view of the store, on its connections: disposing the store ends it.
    public override Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IJobStore>(Store.ForNamespace(namespaceName));
    }

    // A pool of its own, as each node has, so racing callers use separate connections and stores.
    public override Task<IJobStore> OpenNodeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var node = _frozen?.CreateStore() ?? Db.CreateStore(loggerFactory: _loggerFactory);
        lock (_opened)
        {
            _opened.Add(node);
        }

        return Task.FromResult<IJobStore>(node);
    }

    // A connection of its own, as an application's: the suite disposes the transaction, this instance the connection.
    public override async Task<DbTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        var connection = await Db.OpenAsync();
        lock (_connections)
        {
            _connections.Add(connection);
        }

        return await connection.BeginTransactionAsync(ct);
    }

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Db.ExecuteAsync(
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
            """);
    }

    // The Docker VM's clock can step back a few milliseconds between two statements, so a store whose now() is frozen
    // takes over; passing time still moves the stored times back.
    public override async Task FreezeTimeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_frozen is null)
        {
            _frozen = await FrozenNow.InstallAsync(Db);
            _frozenStore = _frozen.CreateStore();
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
            await Db.ExecuteAsync($"UPDATE bellhop.jobs SET lease_expires_at = lease_expires_at - {Interval(expires - now)} WHERE id = {PostgresJobs.Number(id)}");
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
            var (by, number) = (Interval(old - now), PostgresJobs.Number(id));
            await Db.ExecuteAsync(
                $"""
                UPDATE bellhop.job_transitions SET at = at - {by} WHERE job_id = {number};
                UPDATE bellhop.jobs SET created_at = created_at - {by} WHERE id = {number};
                """);
        }
    }

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return UpdateJobAsync(id, FormattableString.Invariant($"state = {(int)state}"));
    }

    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return UpdateJobAsync(id, string.Create(CultureInfo.InvariantCulture, $"created_at = '{createdAt.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00'"));
    }

    public override async Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var removed = await Db.ScalarAsync<long>(
            $"WITH removed AS (DELETE FROM bellhop.recurring_occurrences WHERE name = '{recurringName.Replace("'", "''", StringComparison.Ordinal)}' RETURNING 1) SELECT count(*) FROM removed");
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
        ct.ThrowIfCancellationRequested();
        var after = await Db.ScalarAsync<long>("SELECT txid_current()");
        await Polling.UntilAsync(
            async () => await Db.ScalarAsync<long>("SELECT txid_snapshot_xmin(txid_current_snapshot())") > after,
            $"every transaction up to {after} on the server has ended");
    }

    public override Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return PostgresJobs.AllAsync(Db, _store);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }

        foreach (var node in _opened)
        {
            await node.DisposeAsync();
        }

        if (_frozenStore is not null)
        {
            await _frozenStore.DisposeAsync();
        }

        await _store.DisposeAsync();
        await Db.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    // A second more than asked, as now() can step back a little between two statements.
    private static string Microseconds(TimeSpan time) =>
        ((time + TimeSpan.FromSeconds(1)).Ticks / TimeSpan.TicksPerMicrosecond).ToString(CultureInfo.InvariantCulture);

    private static string Interval(TimeSpan time) => $"interval '{Microseconds(time)} microseconds'";

    private async Task UpdateJobAsync(JobId id, string set)
    {
        var updated = await Db.ScalarAsync<long>(
            $"WITH updated AS (UPDATE bellhop.jobs SET {set} WHERE id = {PostgresJobs.Number(id)} RETURNING 1) SELECT count(*) FROM updated");
        if (updated == 0)
        {
            throw new InvalidOperationException($"The store has no job {id}.");
        }
    }
}
