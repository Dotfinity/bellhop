namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// A statement of the store with the values the store binds to its parameters for one read or write, by name without
/// the @; a parameter the statement names and this leaves out is bound to null, but @namespace, which the store always
/// binds, to the default namespace.
/// </summary>
internal sealed record InventoryStatement(string Sql, IReadOnlyDictionary<string, object?> Parameters)
{
    public InventoryStatement(string sql)
        : this(sql, new Dictionary<string, object?>(StringComparer.Ordinal))
    {
    }
}
