using Bellhop.PostgreSql.Schema;

namespace Bellhop.PostgreSql;

/// <summary>Configures the PostgreSQL store, in <c>UsePostgres</c>.</summary>
public sealed class PostgreSqlStoreOptions
{
    /// <summary>
    /// The PostgreSQL schema that holds every Bellhop table, index and sequence; "bellhop" by default. Nodes that share
    /// a store use the same schema; applications with different schemas in one database do not see each other's jobs.
    /// </summary>
    /// <remarks>
    /// 1 to 63 lowercase letters a-z, digits or underscores, starting with a letter or an underscore and not with
    /// <c>pg_</c>. Another value fails the host's start with a message that names this option. The migrations create the
    /// schema when it does not exist; it may also be created beforehand, for example to give it an owner.
    /// </remarks>
    public string Schema { get; set; } = SchemaName.Default;
}
