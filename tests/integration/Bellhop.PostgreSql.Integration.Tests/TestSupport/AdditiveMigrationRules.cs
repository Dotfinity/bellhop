using System.Text.RegularExpressions;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The check that a migration within a major version only adds objects or widens existing ones, so nodes of the
/// release before keep working on the schema it leaves. It reads the migration's SQL statement by statement and reports
/// each one that removes, renames or narrows something, that the release before could not write through, or that is not
/// one of the few forms it knows to be additive.
/// </summary>
/// <remarks>
/// <para>
/// It refuses whatever it cannot show is additive: a statement passes only in one of the forms below and only when no
/// refusal rule matches it. A column's type may change only to the same type or a known widening of the type it has
/// before the migration (integers to a wider integer, varchar to text), so the check needs the columns' current types.
/// A statement it refuses needs a new major version, or a change to this check that says why it is safe.
/// </para>
/// <para>
/// One such change: a unique index may be dropped and re-created under its own name in the same migration, over its old
/// columns in their order followed by columns the migration adds, with the same predicate. Rows the old index accepted
/// already differ in its old columns, so the new one accepts every one of them: it widens what the table accepts, and
/// keeping the name keeps a violation of it recognisable to both releases. Any other drop of an index, and any other
/// unique index over an existing column, is refused as before.
/// </para>
/// </remarks>
public static partial class AdditiveMigrationRules
{
    private const string _notKnownToAdd =
        "is not a statement the check knows only adds or widens (CREATE of a new object, ADD COLUMN, DROP NOT NULL, " +
        "SET DEFAULT, a widening TYPE change, INSERT ... ON CONFLICT DO NOTHING or the version stamp)";

    private static readonly (Regex Pattern, string Why)[] _refusals =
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

    private static readonly Regex[] _additiveForms = [CreateObject(), AddColumn(), WidenColumn(), InsertIfMissing(), VersionStamp()];

    private static readonly HashSet<(string From, string To)> _integerWidenings =
        [("smallint", "integer"), ("smallint", "bigint"), ("integer", "bigint")];

    private static readonly Dictionary<string, string> _typeAliases = new(StringComparer.Ordinal)
    {
        ["int2"] = "smallint",
        ["int"] = "integer",
        ["int4"] = "integer",
        ["int8"] = "bigint",
    };

    /// <summary>
    /// Each statement of <paramref name="sql"/> that breaks the rule, with why. <paramref name="columnTypes"/> holds the
    /// type of every column before the migration, keyed by <c>table.column</c>, as PostgreSQL's <c>format_type</c>
    /// writes it. <paramref name="uniqueIndexes"/> holds the unique indexes before it, as <see cref="UniqueIndexes"/>
    /// reads them; without it no unique index can be replaced.
    /// </summary>
    public static IReadOnlyList<string> Violations(
        string sql, IReadOnlyDictionary<string, string> columnTypes, IReadOnlyDictionary<string, string>? uniqueIndexes = null)
    {
        var statements = Statements(sql).ToList();
        var additions = statements.Select(static s => AddColumn().Match(s)).Where(static m => m.Success).ToList();
        // Only a column that rows of the release before leave null: a default or a generated value would give each of
        // them one, which a unique index over it could refuse.
        var added = additions.Where(static m => !FilledColumn().IsMatch(m.Value)).Select(ColumnOf).ToHashSet(StringComparer.Ordinal);
        // A replaced unique index may only add columns that every row of the release before gets a value in, by a
        // default: rows left null never collide, so two active holders of one key could be stored.
        var defaulted = additions.Where(static m => DefaultedColumn().IsMatch(m.Value) && !ComputedColumn().IsMatch(m.Value))
            .Select(ColumnOf).ToHashSet(StringComparer.Ordinal);
        var replacements = Replacements(statements, defaulted, uniqueIndexes ?? new Dictionary<string, string>());
        return [.. statements.Where(statement => !replacements.Contains(statement))
            .SelectMany(statement => Problems(statement, columnTypes, added).Select(why => $"\"{statement}\" {why}"))];
    }

    /// <summary>
    /// The unique indexes that the migrations in <paramref name="sql"/>, in order, leave, by name: the statement that
    /// created each one last, as <see cref="Violations"/> reads statements.
    /// </summary>
    public static IReadOnlyDictionary<string, string> UniqueIndexes(IEnumerable<string> sql)
    {
        var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var statement in sql.SelectMany(Statements))
        {
            if (UniqueIndexDefinition().Match(statement) is { Success: true } index)
            {
                indexes[index.Groups["name"].Value] = statement;
            }
        }

        return indexes;
    }

    // The statements that drop a unique index and re-create it as the remarks allow; both of a pair, or neither.
    private static HashSet<string> Replacements(
        List<string> statements, HashSet<string> addedColumns, IReadOnlyDictionary<string, string> uniqueIndexes)
    {
        var replacements = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < statements.Count; i++)
        {
            if (DropIndex().Match(statements[i]) is not { Success: true } drop ||
                !uniqueIndexes.TryGetValue(TableName(drop.Groups["name"].Value), out var before) ||
                UniqueIndexDefinition().Match(before) is not { Success: true } old)
            {
                continue;
            }

            var created = statements.Skip(i + 1)
                .Select(static s => UniqueIndexDefinition().Match(s))
                .FirstOrDefault(m => m.Success && m.Groups["name"].Value == old.Groups["name"].Value);
            if (created is null)
            {
                continue;
            }

            var table = TableName(old.Groups["table"].Value);
            var oldColumns = Columns(old);
            var newColumns = Columns(created);
            var widens = TableName(created.Groups["table"].Value) == table
                && created.Groups["predicate"].Value == old.Groups["predicate"].Value
                && newColumns.Count > oldColumns.Count
                && newColumns.Take(oldColumns.Count).SequenceEqual(oldColumns, StringComparer.Ordinal)
                && newColumns.Skip(oldColumns.Count).All(c => addedColumns.Contains($"{table}.{c}"));
            if (widens)
            {
                replacements.Add(statements[i]);
                replacements.Add(created.Value);
            }
        }

        return replacements;
    }

    private static List<string> Columns(Match index) => [.. index.Groups["columns"].Value.Split(',').Select(static c => c.Trim())];

    private static string ColumnOf(Match addColumn) => $"{TableName(addColumn.Groups["table"].Value)}.{addColumn.Groups["column"].Value}";

    private static IEnumerable<string> Problems(string statement, IReadOnlyDictionary<string, string> columnTypes, HashSet<string> added)
    {
        var refused = _refusals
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

        return _additiveForms.Any(form => form.IsMatch(statement)) ? [] : [_notKnownToAdd];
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
            || _integerWidenings.Contains((from, to))
            || (to == "text" && from.StartsWith("character varying", StringComparison.Ordinal));
        return widens ? null : $"changes {column} from {from} to {to}, which is not a widening the check knows";
    }

    private static string Normalise(string type)
    {
        var lower = type.Trim().ToLowerInvariant();
        return _typeAliases.GetValueOrDefault(lower, lower);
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

    [GeneratedRegex(@"\bDEFAULT\b", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultedColumn();

    [GeneratedRegex(@"\b(GENERATED|IDENTITY)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ComputedColumn();

    [GeneratedRegex(@"^DROP\s+INDEX\s+(IF\s+EXISTS\s+)?(?<name>\S+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DropIndex();

    // UniqueIndexOn with the index's name and its predicate.
    [GeneratedRegex(@"^CREATE\s+UNIQUE\s+INDEX\s+(IF\s+NOT\s+EXISTS\s+)?(?<name>\w+)\s+ON\s+(ONLY\s+)?(?<table>\S+)\s*\((?<columns>\s*\w+(\s*,\s*\w+)*\s*)\)(\s+WHERE\s+(?<predicate>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex UniqueIndexDefinition();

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
