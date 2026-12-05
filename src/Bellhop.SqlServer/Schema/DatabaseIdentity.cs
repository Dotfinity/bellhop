using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Schema;

/// <summary>
/// Which database a connection is on, as <see cref="StoreSql.ReadDatabaseIdentity"/> reads it: two connections are to
/// the same database when all three values are equal. A database restored or copied elsewhere gets a new creation date.
/// </summary>
/// <param name="DatabaseId">The database's id on its server.</param>
/// <param name="ServiceBrokerGuid">
/// The database's Service Broker identifier, which tells apart databases of one id on different servers.
/// </param>
/// <param name="CreatedAt">When the database was created, restored or attached.</param>
internal sealed record DatabaseIdentity(int DatabaseId, Guid ServiceBrokerGuid, DateTime CreatedAt)
{
    public static DatabaseIdentity Read(SqlDataReader reader) => new(reader.GetInt32(0), reader.GetGuid(1), reader.GetDateTime(2));
}
