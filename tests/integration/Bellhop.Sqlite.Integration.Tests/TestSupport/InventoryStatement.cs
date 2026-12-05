namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// A statement of the store with the values the store binds to its parameters for one read or write, by name without
/// the @. Every parameter the statement names must be given, null included, so a name the case misspells fails rather
/// than binds null; only @namespace, which the store always binds, may be left out for the default namespace.
/// </summary>
internal sealed record InventoryStatement(string Sql, IReadOnlyDictionary<string, object?> Parameters)
{
    public InventoryStatement(string sql)
        : this(sql, new Dictionary<string, object?>(StringComparer.Ordinal))
    {
    }
}
