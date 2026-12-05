using Bellhop.SqlServer.Schema;

namespace Bellhop.SqlServer;

/// <summary>Configures the SQL Server store, in <c>UseSqlServer</c>.</summary>
public sealed class SqlServerStoreOptions
{
    /// <summary>
    /// The SQL Server schema that holds every Bellhop table, index and sequence; "bellhop" by default. Nodes that share
    /// a store use the same schema; applications with different schemas in one database do not see each other's jobs.
    /// </summary>
    /// <remarks>
    /// 1 to 128 lowercase letters a-z, digits or underscores, starting with a letter or an underscore, and not one of
    /// SQL Server's own schemas: <c>sys</c>, <c>information_schema</c>, <c>guest</c> or a name starting with
    /// <c>db_</c>. Another value fails the host's start with a message that names this option. The migrations create the
    /// schema when it does not exist; it may also be created beforehand, for example to give it an owner.
    /// </remarks>
    public string Schema { get; set; } = SchemaName.Default;
}
