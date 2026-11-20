using System.Text.RegularExpressions;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The check that a migration within a major version only adds objects or widens existing ones, so nodes of the
/// release before keep working on the schema it leaves. It reads the migration's SQL statement by statement and reports
/// each one that removes, renames or narrows something, that the release before could not write through, or that is not
/// one of the few forms it knows to be additive.
/// </summary>
/// <remarks>
/// It refuses whatever it cannot show is additive: a statement passes only in one of the forms below and only when no
/// refusal rule matches it. A column's type may change only to the same type or a known widening of the type it has
/// before the migration (integers to a wider integer, varchar to text), so the check needs the columns' current types.
/// A statement it refuses needs a new major version, or a change to this check that says why it is safe.
/// </remarks>
public static partial class AdditiveMigrationRules
{
    private const string NotKnownToAdd =
        "is not a statement the check knows only adds or widens (CREATE of a new object, ADD COLUMN, DROP NOT NULL, " +
        "SET DEFAULT, a widening TYPE change, INSERT ... ON CONFLICT DO NOTHING or the version stamp)";

    private static readonly (Regex Pattern, string Why)[] Refusals =
    [
        (Drop(), "drops an object, a column, a constraint or a default"),
        (Rename(), "renames an object or a column"),
        (RemoveRows(), "removes rows"),
        (SetNotNull(), "narrows a column to NOT NULL"),
        (AddConstraint(), "adds a constraint, which narrows what the table accepts"),
        (UniqueIndex(), "adds a unique index over a column the release before has, which narrows what the table accepts"),
        (RequiredColumn(), "adds a NOT NULL column without a default, which the release before cannot insert into"),
        (Replace(), "replaces an existing object"),
    ];

    private static readonly Regex[] AdditiveForms = [CreateObject(), AddColumn(), WidenColumn(), InsertIfMissing(), VersionStamp()];

    private static readonly HashSet<(string From, string To)> IntegerWidenings =
        [("smallint", "integer"), ("smallint", "bigint"), ("integer", "bigint")];

    private static readonly Dictionary<string, string> TypeAliases = new(StringComparer.Ordinal)
    {
        ["int2"] = "smallint",
        ["int"] = "integer",
        ["int4"] = "integer",
        ["int8"] = "bigint",
    };

    /// <summary>
    /// Each statement of <paramref name="sql"/> that breaks the rule, with why. <paramref name="columnTypes"/> holds the
    /// type of every column before the migration, keyed by <c>table.column</c>, as PostgreSQL's <c>format_type</c>
    /// writes it.
    /// </summary>
    public static IReadOnlyList<string> Violations(string sql, IReadOnlyDictionary<string, string> columnTypes)
    {
        var statements = Statements(sql).ToList();
        // Only a column that rows of the release before leave null: a default or a generated value would give each of
        // them one, which a unique index over it could refuse.
        var added = statements.Where(static s => !FilledColumn().IsMatch(s)).Select(static s => AddColumn().Match(s)).Where(static m => m.Success)
            .Select(static m => $"{TableName(m.Groups["table"].Value)}.{m.Groups["column"].Value}")
            .ToHashSet(StringComparer.Ordinal);
        return [.. statements.SelectMany(statement => Problems(statement, columnTypes, added).Select(why => $"\"{statement}\" {why}"))];
    }

    private static IEnumerable<string> Problems(string statement, IReadOnlyDictionary<string, string> columnTypes, HashSet<string> added)
    {
        var refused = Refusals
            .Where(rule => rule.Pattern.IsMatch(statement) && !(rule.Pattern == UniqueIndex() && IndexesOnlyAddedColumns(statement, added)))
            .Select(rule => rule.Why)
            .ToList();
        if (refused.Count > 0)
        {
            return refused;
        }

        if (TypeChange().Match(statement) is { Success: true } change)
        {
            return TypeChangeProblem(change, columnTypes) is { } problem ? [problem] : [];
        }

        return AdditiveForms.Any(form => form.IsMatch(statement)) ? [] : [NotKnownToAdd];
    }

    // A unique index over columns the same migration adds holds no entry of the release before, which never writes
    // them, so it narrows nothing that release does. Its WHERE clause may name any column: it only leaves rows out.
    private static bool IndexesOnlyAddedColumns(string statement, HashSet<string> added)
    {
        if (UniqueIndexOn().Match(statement) is not { Success: true } index)
        {
            return false;
        }

        var table = TableName(index.Groups["table"].Value);
        return index.Groups["columns"].Value.Split(',').Select(static c => c.Trim()).All(c => added.Contains($"{table}.{c}"));
    }

    private static string TableName(string qualified) => qualified[(qualified.LastIndexOf('.') + 1)..].Trim('"');

    private static string? TypeChangeProblem(Match change, IReadOnlyDictionary<string, string> columnTypes)
    {
        var table = change.Groups["table"].Value;
        var column = $"{TableName(table)}.{change.Groups["column"].Value}";
        if (!columnTypes.TryGetValue(column, out var from))
        {
            return $"changes the type of {column}, a column the check does not know";
        }

        var to = Normalise(change.Groups["type"].Value);
        var widens = to == from
            || IntegerWidenings.Contains((from, to))
            || (to == "text" && from.StartsWith("character varying", StringComparison.Ordinal));
        return widens ? null : $"changes {column} from {from} to {to}, which is not a widening the check knows";
    }

    private static string Normalise(string type)
    {
        var lower = type.Trim().ToLowerInvariant();
        return TypeAliases.GetValueOrDefault(lower, lower);
    }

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

    // On an existing table, a constraint narrows what it accepts, also one declared with a new column.
    [GeneratedRegex(@"^ALTER\s+TABLE\b.*\b(CONSTRAINT|PRIMARY\s+KEY|UNIQUE|CHECK|REFERENCES|FOREIGN\s+KEY|EXCLUDE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AddConstraint();

    [GeneratedRegex(@"\bCREATE\s+UNIQUE\s+INDEX\b", RegexOptions.IgnoreCase)]
    private static partial Regex UniqueIndex();

    // Plain column names only: an expression in the list makes it no match, so the index is refused.
    [GeneratedRegex(@"^CREATE\s+UNIQUE\s+INDEX\s+(IF\s+NOT\s+EXISTS\s+)?\w+\s+ON\s+(ONLY\s+)?(?<table>\S+)\s*\((?<columns>\s*\w+(\s*,\s*\w+)*\s*)\)(\s+WHERE\s+.+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex UniqueIndexOn();

    [GeneratedRegex(@"\b(DEFAULT|GENERATED|IDENTITY)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FilledColumn();

    [GeneratedRegex(@"\bADD\s+(COLUMN\s+)?(IF\s+NOT\s+EXISTS\s+)?\w+\s+[^,]*\bNOT\s+NULL\b(?![^,]*\bDEFAULT\b)", RegexOptions.IgnoreCase)]
    private static partial Regex RequiredColumn();

    [GeneratedRegex(@"\bCREATE\s+OR\s+REPLACE\b", RegexOptions.IgnoreCase)]
    private static partial Regex Replace();

    [GeneratedRegex(@"^CREATE\s+(SCHEMA|TABLE|SEQUENCE|TYPE|VIEW|INDEX|UNIQUE\s+INDEX)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CreateObject();

    // One action per statement: a comma could start a second one the form does not cover.
    [GeneratedRegex(@"^ALTER\s+TABLE\s+(IF\s+EXISTS\s+)?(ONLY\s+)?(?<table>\S+)\s+ADD\s+COLUMN\s+(IF\s+NOT\s+EXISTS\s+)?(?<column>\w+)\s+[^,]+$", RegexOptions.IgnoreCase)]
    private static partial Regex AddColumn();

    [GeneratedRegex(@"^ALTER\s+TABLE\s+(IF\s+EXISTS\s+)?(ONLY\s+)?\S+\s+ALTER\s+(COLUMN\s+)?\w+\s+(DROP\s+NOT\s+NULL|SET\s+DEFAULT\s+[^,]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex WidenColumn();

    // The type group takes the rest of the statement, so a USING clause or a second action makes it no known type.
    [GeneratedRegex(@"^ALTER\s+TABLE\s+(IF\s+EXISTS\s+)?(ONLY\s+)?(?<table>\S+)\s+ALTER\s+(COLUMN\s+)?(?<column>\w+)\s+(SET\s+DATA\s+)?TYPE\s+(?<type>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TypeChange();

    [GeneratedRegex(@"^INSERT\s+INTO\s+.+\s+ON\s+CONFLICT\s+DO\s+NOTHING$", RegexOptions.IgnoreCase)]
    private static partial Regex InsertIfMissing();

    [GeneratedRegex(@"^UPDATE\s+\S+\.store_state\s+SET\s+schema_version\s*=\s*\d+\s+WHERE\s+schema_version\s*<\s*\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionStamp();

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
