using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>A command of the store with the parameters the store gives it for one read or write.</summary>
internal sealed record InventoryStatement(string Sql, Action<SqlParameterCollection> Parameters);
