using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>A statement of the store with the parameters the store gives it for one read or write.</summary>
internal sealed record InventoryStatement(string Sql, Action<NpgsqlParameterCollection> Parameters);
