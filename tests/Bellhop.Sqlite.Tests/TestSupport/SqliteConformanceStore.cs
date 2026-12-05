using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Sqlite.Schema;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// The SQLite store under the conformance suite, on a database file of its own with the schema migrated. The store's
/// clock is the host's <see cref="TimeProvider"/>, here a fake one that passing time advances; the writes no store
/// member makes are SQL on the file.
/// </summary>
/// <remarks>
/// One node owns a SQLite file, so the adapter opens no second node: the race checks run their callers at once on the
/// one store, as the workers of one node do. Another namespace is the store's own view of it, over the same pool and
/// write gate, as the node's namespaces share them.
/// </remarks>
internal sealed class SqliteConformanceStore : ConformanceStore
{
    private readonly SqliteTestDatabase _database;
    private readonly FakeTimeProvider _clock;
    private readonly SqliteJobStore _store;
    private readonly List<SqliteConnection> _connections = [];

    private SqliteConformanceStore(SqliteTestDatabase database, FakeTimeProvider clock, SqliteJobStore store)
    {
        _database = database;
        _clock = clock;
        _store = store;
    }

    /// <inheritdoc/>
    public override IJobStore Store => _store;

    /// <summary>The store's database file, for what a test writes or reads by SQL.</summary>
    public SqliteTestDatabase Database => _database;

    /// <summary>Creates a database file of its own, migrates the store's schema in it and puts the store on it.</summary>
    /// <param name="ct">Cancels the migration.</param>
    public static async Task<SqliteConformanceStore> CreateAsync(CancellationToken ct)
    {
        var database = SqliteTestDatabase.Create();
        try
        {
            var clock = new FakeTimeProvider(ConformanceTime.Start);
            var store = database.CreateStore(clock: clock);
            await store.MigrateAsync(ct);
            return new SqliteConformanceStore(database, clock, store);
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates a database file of its own holding the store's migrations up to <paramref name="version"/> alone, as a node
    /// of an earlier release left it, and puts the store on it as it is, as a node with AutoMigrate off runs on it.
    /// </summary>
    /// <param name="version">The last migration applied.</param>
    public static async Task<SqliteConformanceStore> CreateAtVersionAsync(int version)
    {
        var database = SqliteTestDatabase.Create();
        try
        {
            await database.ExecuteAsync("PRAGMA journal_mode = WAL");
            await database.ExecuteAsync(string.Concat(EmbeddedMigrations.All.Where(m => m.Version <= version).Select(m => m.Render("bellhop"))));
            var clock = new FakeTimeProvider(ConformanceTime.Start);
            return new SqliteConformanceStore(database, clock, database.CreateStore(clock: clock));
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public override Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IJobStore>(_store.ForNamespace(namespaceName));
    }

    // A connection of its own on the store's file, as an application's: the suite disposes the transaction, this
    // instance the connection.
    public override async Task<DbTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        var connection = await _database.OpenAsync();
        lock (_connections)
        {
            _connections.Add(connection);
        }

        return connection.BeginTransaction();
    }

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _clock.Advance(time);
        return Task.CompletedTask;
    }

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct) =>
        UpdateJobAsync(id, "state", (long)state, ct);

    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct) =>
        UpdateJobAsync(id, "created_at", createdAt.UtcTicks, ct);

    public override async Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM \"bellhop_recurring_occurrences\" WHERE namespace = @namespace AND name = @name";
        command.Parameters.AddWithValue("@namespace", StoreNamespace.Default);
        command.Parameters.AddWithValue("@name", recurringName);
        if (await command.ExecuteNonQueryAsync(ct) == 0)
        {
            throw new InvalidOperationException($"The recurring job {recurringName} has no occurrences.");
        }
    }

    // Read from the table, not through QueryJobsAsync, which some checks test against this.
    public override async Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        var ids = new List<long>();
        await using (var connection = await _database.OpenAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM \"bellhop_jobs\" WHERE namespace = @namespace ORDER BY id";
            command.Parameters.AddWithValue("@namespace", StoreNamespace.Default);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        var jobs = new List<JobInfo>(ids.Count);
        foreach (var id in ids)
        {
            var jobId = new JobId(id.ToString("D19", CultureInfo.InvariantCulture));
            jobs.Add(await _store.GetJobAsync(jobId, ct) ?? throw new InvalidOperationException($"Job {jobId} is gone."));
        }

        return jobs;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        // The file is deleted also when releasing what used it fails, or each failing test would leave one behind.
        try
        {
            List<SqliteConnection> connections;
            lock (_connections)
            {
                connections = [.. _connections];
            }

            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
        finally
        {
            // Disposes the store, which releases its pooled connections, then deletes the file.
            await _database.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    private async Task UpdateJobAsync(JobId id, string column, long value, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE \"bellhop_jobs\" SET {column} = @value WHERE id = @id";
        command.Parameters.AddWithValue("@value", value);
        command.Parameters.AddWithValue("@id", long.Parse(id.Value, CultureInfo.InvariantCulture));
        if (await command.ExecuteNonQueryAsync(ct) == 0)
        {
            throw new InvalidOperationException($"The store has no job {id}.");
        }
    }
}
