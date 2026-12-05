using System.Globalization;
using System.Text.RegularExpressions;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// A database file of its own for one test, in a new temporary directory. Disposing it disposes every store it created,
/// then deletes the directory, which fails when a connection still holds the file: a store must release it on dispose.
/// </summary>
internal sealed partial class SqliteTestDatabase : IAsyncDisposable
{
    private readonly List<ServiceProvider> _providers = [];

    private SqliteTestDatabase(string directory)
    {
        Directory = directory;
        FilePath = Path.Combine(directory, "bellhop.db");
        ConnectionString = new SqliteConnectionStringBuilder { DataSource = FilePath }.ToString();
    }

    /// <summary>The temporary directory that holds the file, with its write-ahead log beside it.</summary>
    public string Directory { get; }

    /// <summary>The database file, which does not exist until something opens it.</summary>
    public string FilePath { get; }

    /// <summary>The connection string an application gives <c>UseSqlite</c>.</summary>
    public string ConnectionString { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A new directory, with no database file in it yet.</summary>
    public static SqliteTestDatabase Create()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bellhop-sqlite-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        return new SqliteTestDatabase(directory);
    }

    /// <summary>
    /// The store on this file as an application creates it: <c>UseSqlite</c> in a service provider of its own, which this
    /// database disposes, and with it the store.
    /// </summary>
    /// <param name="configure">Sets the store's options; the defaults when null.</param>
    /// <param name="clock">The host's clock; a fake one when null.</param>
    /// <param name="loggerFactory">The host's logging; none when null.</param>
    /// <param name="namespaceName">The node's namespace.</param>
    /// <param name="connectionString">The connection string given to <c>UseSqlite</c>; this file's when null.</param>
    public SqliteJobStore CreateStore(
        Action<SqliteStoreOptions>? configure = null,
        TimeProvider? clock = null,
        ILoggerFactory? loggerFactory = null,
        string namespaceName = StoreNamespace.Default,
        string? connectionString = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock ?? new FakeTimeProvider());
        if (loggerFactory is not null)
        {
            services.AddSingleton(loggerFactory);
        }

        services.AddBellhop(bellhop => bellhop
            .UseSqlite(connectionString ?? ConnectionString, configure)
            .Configure(options => options.Namespace = namespaceName));
        var provider = services.BuildServiceProvider();
        lock (_providers)
        {
            _providers.Add(provider);
        }

        return (SqliteJobStore)provider.GetRequiredService<IJobStore>();
    }

    /// <summary>
    /// A connection of the test's own, outside every store, that is never pooled: disposing it releases the file. The
    /// caller disposes it.
    /// </summary>
    public async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(ConnectionString) { Pooling = false }.ToString());
        try
        {
            await connection.OpenAsync(Ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs SQL on a connection of its own, as a DBA applying a script with sqlite3 would; several statements run in order.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The first column of every row <paramref name="sql"/> returns, as text, on a connection of its own.</summary>
    public async Task<IReadOnlyList<string>> ReadAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "");
        }

        return rows;
    }

    /// <summary>
    /// The file's schema, one line per object of SQLite's catalog (type, name, table and its SQL with white space folded),
    /// followed by the rows of the version and counter tables of <paramref name="tablePrefix"/>: equal for two files that
    /// hold the same Bellhop schema. Empty for a file with no objects.
    /// </summary>
    public async Task<IReadOnlyList<string>> SnapshotAsync(string tablePrefix = "bellhop")
    {
        var lines = new List<string>(await ReadAsync(
            "SELECT type || ' ' || name || ' ON ' || tbl_name || ': ' || coalesce(sql, '') FROM sqlite_master ORDER BY type, name"));
        for (var i = 0; i < lines.Count; i++)
        {
            lines[i] = WhiteSpace().Replace(lines[i], " ").Trim();
        }

        var tables = await ReadAsync("SELECT name FROM sqlite_master WHERE type = 'table'");
        if (tables.Contains($"{tablePrefix}_store_state"))
        {
            lines.AddRange(await ReadAsync(
                $"SELECT 'state version=' || schema_version || ' maintenance=' || maintenance_on FROM \"{tablePrefix}_store_state\""));
        }

        if (tables.Contains($"{tablePrefix}_counters"))
        {
            lines.AddRange(await ReadAsync($"SELECT 'counter ' || name || '=' || value FROM \"{tablePrefix}_counters\" ORDER BY name"));
        }

        return lines;
    }

    /// <summary>The names of every table and index in the file, as SQLite's catalog keeps them, but SQLite's own.</summary>
    public Task<IReadOnlyList<string>> ObjectNamesAsync() =>
        ReadAsync("SELECT name FROM sqlite_master WHERE name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name");

    public async ValueTask DisposeAsync()
    {
        // Each provider disposes the store it created, which releases the store's pooled connections.
        List<ServiceProvider> providers;
        lock (_providers)
        {
            providers = [.. _providers];
            _providers.Clear();
        }

        foreach (var provider in providers)
        {
            await provider.DisposeAsync();
        }

        await DeleteDirectoryAsync();
    }

    // Windows refuses to delete a file that a handle still holds; a closed handle can take a moment to go.
    private async Task DeleteDirectoryAsync()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 40)
                {
                    throw new IOException(
                        $"The test database {FilePath} is still open after every store and connection of the test was disposed.",
                        exception);
                }

                await Task.Delay(50, CancellationToken.None);
            }
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
