using Bellhop.PostgreSql;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

#pragma warning disable IDE0130 // In the namespace it extends, so UsePostgres needs no using.
namespace Bellhop;

/// <summary>Selects the PostgreSQL store for Bellhop.</summary>
public static class BellhopPostgresBuilderExtensions
{
    /// <summary>
    /// Uses PostgreSQL as Bellhop's store. Bellhop keeps its tables in a schema of their own, "bellhop" by default,
    /// which the node creates and upgrades when the host starts while <c>Bellhop:AutoMigrate</c> is on, its default.
    /// With it off, a DBA applies the script from <see cref="BellhopSchema.GetScript"/> instead.
    /// </summary>
    /// <remarks>
    /// Registering does no I/O: the store is created, and its options checked, when the host starts. The store works in
    /// the node's namespace (<see cref="BellhopOptions.Namespace"/>): applications that share the database and the
    /// schema under different namespaces each see only their own jobs and recurring jobs. Nothing of Entity Framework
    /// Core is needed. The connection string is never logged.
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="connectionString">The Npgsql connection string of the database.</param>
    /// <param name="configure">Sets the store's options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public static BellhopBuilder UsePostgres(
        this BellhopBuilder builder, string connectionString, Action<PostgreSqlStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var options = new PostgreSqlStoreOptions();
        configure?.Invoke(options);
        return builder.UseStore(services => new PostgreSqlJobStore(
            connectionString,
            options,
            services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace));
    }
}
