using System.Text.RegularExpressions;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The check that a migration within a major version only adds objects or widens existing ones, so nodes of the
/// release before keep working on the schema it leaves. It reads the migration's SQL statement by statement and reports
/// each one that removes, renames or narrows something, or that the release before could not write through.
/// </summary>
/// <remarks>
/// It errs on the side of refusing: a change it cannot tell is a widening (a column type other than bigint or text) is
/// refused, and the migration needs a new major version or a change to this check that says why it is safe.
/// </remarks>
public static partial class AdditiveMigrationRules
{
    private static readonly (Regex Pattern, string Why)[] Rules =
    [
        (Drop(), "drops an object, a column, a constraint or a default"),
        (Rename(), "renames an object or a column"),
        (RemoveRows(), "removes rows"),
        (SetNotNull(), "narrows a column to NOT NULL"),
        (NarrowingType(), "changes a column's type to one that may not hold every value it held"),
        (AddConstraint(), "adds a constraint, which narrows what the table accepts"),
        (UniqueIndex(), "adds a unique index, which narrows what the table accepts"),
        (RequiredColumn(), "adds a NOT NULL column without a default, which the release before cannot insert into"),
        (Replace(), "replaces an existing object"),
    ];

    /// <summary>Each statement of <paramref name="sql"/> that breaks the rule, with why.</summary>
    public static IReadOnlyList<string> Violations(string sql) =>
        [
            .. Statements(sql).SelectMany(statement => Rules
                .Where(rule => rule.Pattern.IsMatch(statement))
                .Select(rule => $"\"{statement}\" {rule.Why}")),
        ];

    private static IEnumerable<string> Statements(string sql) =>
        LineComment().Replace(sql, string.Empty)
            .Split(';')
            .Select(s => Whitespace().Replace(s, " ").Trim())
            .Where(s => s.Length > 0);

    // DROP NOT NULL widens a column, so it is the one DROP allowed.
    [GeneratedRegex(@"\bDROP\b(?!\s+NOT\s+NULL\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Drop();

    [GeneratedRegex(@"\bRENAME\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rename();

    [GeneratedRegex(@"^(DELETE|TRUNCATE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RemoveRows();

    [GeneratedRegex(@"\bSET\s+NOT\s+NULL\b", RegexOptions.IgnoreCase)]
    private static partial Regex SetNotNull();

    [GeneratedRegex(@"\bALTER\s+(COLUMN\s+)?\w+\s+(SET\s+DATA\s+)?TYPE\s+(?!(bigint|text)\b)\w+", RegexOptions.IgnoreCase)]
    private static partial Regex NarrowingType();

    [GeneratedRegex(@"\bADD\s+CONSTRAINT\b|\bADD\s+(PRIMARY\s+KEY|UNIQUE|CHECK|FOREIGN\s+KEY|EXCLUDE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AddConstraint();

    [GeneratedRegex(@"\bCREATE\s+UNIQUE\s+INDEX\b", RegexOptions.IgnoreCase)]
    private static partial Regex UniqueIndex();

    [GeneratedRegex(@"\bADD\s+(COLUMN\s+)?(IF\s+NOT\s+EXISTS\s+)?\w+\s+[^,]*\bNOT\s+NULL\b(?![^,]*\bDEFAULT\b)", RegexOptions.IgnoreCase)]
    private static partial Regex RequiredColumn();

    [GeneratedRegex(@"\bCREATE\s+OR\s+REPLACE\b", RegexOptions.IgnoreCase)]
    private static partial Regex Replace();

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
