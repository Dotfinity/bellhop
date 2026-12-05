namespace Bellhop.PostgreSql.Schema;

/// <summary>
/// The rules for the name of the PostgreSQL schema that holds Bellhop's objects. A valid name never needs escaping, so
/// it is safe to put into SQL text.
/// </summary>
internal static class SchemaName
{
    /// <summary>The schema Bellhop uses unless another is configured.</summary>
    public const string Default = "bellhop";

    /// <summary>PostgreSQL's identifier limit (NAMEDATALEN - 1) in bytes; a valid name is ASCII, so also in characters.</summary>
    public const int MaxLength = 63;

    public const string Rule =
        "it must be 1 to 63 lowercase letters a-z, digits or underscores, start with a letter or an " +
        "underscore, and not start with pg_, which PostgreSQL keeps for its own schemas";

    public static bool IsValid(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= MaxLength
        && name[0] is (>= 'a' and <= 'z') or '_'
        && !name.StartsWith("pg_", StringComparison.Ordinal)
        && name.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    /// <summary>The name as a quoted identifier, so a reserved word such as <c>user</c> works too.</summary>
    public static string Quote(string name) => $"\"{name}\"";
}
