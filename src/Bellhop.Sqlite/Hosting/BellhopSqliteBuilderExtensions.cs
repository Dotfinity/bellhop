using Bellhop.Sqlite;
using Bellhop.Sqlite.Schema;
using Bellhop.Sqlite.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

#pragma warning disable IDE0130 // In the namespace it extends, so UseSqlite needs no using.
namespace Bellhop;

/// <summary>Selects the SQLite store for Bellhop.</summary>
public static class BellhopSqliteBuilderExtensions
{
    /// <summary>
    /// Uses a SQLite database file as Bellhop's store, for development and small deployments that run a single node.
    /// Bellhop keeps its tables under a name prefix of their own, "bellhop" by default, which the node creates and
    /// upgrades when the host starts while <c>Bellhop:AutoMigrate</c> is on, its default. With it off, a DBA applies the
    /// script from <see cref="BellhopSchema.GetScript"/> instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One node, with as many workers as it is given, owns the file. Pointing two nodes, or two processes, at one file is
    /// unsupported and its behaviour undefined; the store does not check for it.
    /// </para>
    /// <para>
    /// Registering does no I/O: the store is created, and its options checked, when the host starts. The store's clock is
    /// the host's <see cref="TimeProvider"/>. It works in the node's namespace (<see cref="BellhopOptions.Namespace"/>).
    /// An in-memory database is refused, as every connection would open a database of its own. Nothing of Entity
    /// Framework Core is needed. The connection string is never logged.
    /// </para>
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="connectionString">The Microsoft.Data.Sqlite connection string of the database file.</param>
    /// <param name="configure">Sets the store's options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public static BellhopBuilder UseSqlite(
        this BellhopBuilder builder, string connectionString, Action<SqliteStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var options = new SqliteStoreOptions();
        configure?.Invoke(options);
        return builder.UseStore(services => new SqliteJobStore(
            connectionString,
            options,
            services.GetRequiredService<TimeProvider>(),
            services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace));
    }
}
