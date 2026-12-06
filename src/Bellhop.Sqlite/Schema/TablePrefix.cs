namespace Bellhop.Sqlite.Schema;

/// <summary>
/// The rules for the prefix of Bellhop's table and index names. SQLite has no schemas, so the prefix stands where the
/// PostgreSQL store's schema does: every object is named <c>{prefix}_{name}</c>. A valid prefix never needs escaping, so
/// it is safe to put into SQL text.
/// </summary>
internal static class TablePrefix
{
    /// <summary>The prefix Bellhop uses unless another is configured.</summary>
    public const string Default = "bellhop";

    /// <summary>The PostgreSQL store's limit for its schema name; SQLite has none, and the two rules agree on length.</summary>
    public const int MaxLength = 63;

    public const string Rule =
        "it must be 1 to 63 lowercase letters a-z, digits or underscores, start with a letter or an underscore, and " +
        "not be sqlite or start with sqlite_, since SQLite keeps the names that start with sqlite_ for its own tables";

    // The prefix is followed by an underscore, so "sqlite" itself would name tables sqlite_..., which SQLite refuses.
    private const string _reserved = "sqlite_";

    public static bool IsValid(string? prefix) =>
        !string.IsNullOrEmpty(prefix)
        && prefix.Length <= MaxLength
        && prefix[0] is (>= 'a' and <= 'z') or '_'
        && !(prefix + "_").StartsWith(_reserved, StringComparison.Ordinal)
        && prefix.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    /// <summary>The name of one of Bellhop's tables or indexes as a quoted identifier, so a reserved word works too.</summary>
    public static string Quote(string prefix, string name) => $"\"{prefix}_{name}\"";
}
