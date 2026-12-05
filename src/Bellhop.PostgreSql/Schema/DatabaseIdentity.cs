using Bellhop.PostgreSql.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Schema;

/// <summary>
/// Which database a connection is on, as <see cref="StoreSql.ReadDatabaseIdentity"/> reads it: two connections are to the
/// same database when both values are equal. A restart or a failover changes the start time.
/// </summary>
/// <param name="Oid">The database's oid on its server.</param>
/// <param name="ServerStartedAtMicroseconds">When the server last started, in microseconds since the Unix epoch.</param>
internal sealed record DatabaseIdentity(long Oid, long ServerStartedAtMicroseconds)
{
    public static DatabaseIdentity Read(NpgsqlDataReader reader) => new(reader.GetInt64(0), reader.GetInt64(1));
}
