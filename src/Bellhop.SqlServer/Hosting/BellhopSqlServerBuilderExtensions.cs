using Bellhop.SqlServer;
using Bellhop.SqlServer.Schema;
using Bellhop.SqlServer.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

#pragma warning disable IDE0130 // In the namespace it extends, so UseSqlServer needs no using.
namespace Bellhop;

/// <summary>Selects the SQL Server store for Bellhop.</summary>
public static class BellhopSqlServerBuilderExtensions
{
    /// <summary>
    /// Uses SQL Server, Azure SQL Database or Azure SQL Managed Instance as Bellhop's store. Bellhop keeps its tables in
    /// a schema of their own, "bellhop" by default, which the node creates and upgrades when the host starts while
    /// <c>Bellhop:AutoMigrate</c> is on, its default. With it off, a DBA applies the script from
    /// <see cref="BellhopSchema.GetScript"/> instead.
    /// </summary>
    /// <remarks>
    /// Registering does no I/O: the store is created, and its options checked, when the host starts. The store works in
    /// the node's namespace (<see cref="BellhopOptions.Namespace"/>): applications that share the database and the
    /// schema under different namespaces each see only their own jobs and recurring jobs. Nothing of Entity Framework
    /// Core is needed. SQL Server has no notification a node could listen on, so idle nodes find new work by polling,
    /// every <c>PollInterval</c>. The connection string is never logged.
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="connectionString">The Microsoft.Data.SqlClient connection string of the database.</param>
    /// <param name="configure">Sets the store's options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public static BellhopBuilder UseSqlServer(
        this BellhopBuilder builder, string connectionString, Action<SqlServerStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var options = new SqlServerStoreOptions();
        configure?.Invoke(options);
        return builder.UseStore(services => new SqlServerJobStore(
            connectionString,
            options,
            services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace));
    }
}
