using System.Globalization;
using System.Text.RegularExpressions;
using Item = (string Kind, string Name, string[] Fields);

namespace Bellhop.Packaging.Tests;

/// <summary>
/// The schema diff of the release gate: whether the schema this build's migrations leave is compatible with the one the
/// release baseline's migrations left, so nodes of the baseline keep working on it. Each SQL store's tests read both
/// schemas from the database's catalog into lines of the shape below and compare them with <see cref="Violations"/>.
/// </summary>
/// <remarks>
/// <para>Lines, one per object, names without the schema or the table prefix:</para>
/// <list type="bullet">
/// <item><c>table &lt;table&gt;</c></item>
/// <item><c>column &lt;table&gt;.&lt;column&gt; | &lt;type&gt; | null|not null | default &lt;expression&gt;|no default [| &lt;other properties&gt;]</c>,
/// the other properties being identity, generation, collation and the like, as the store writes them.</item>
/// <item><c>index &lt;table&gt;.&lt;index&gt; | unique|non-unique | &lt;key columns&gt; | &lt;the rest: method, included columns, predicate&gt;</c></item>
/// <item><c>constraint &lt;table&gt;.&lt;constraint&gt; | &lt;its columns&gt; | &lt;definition&gt;</c></item>
/// <item><c>version &lt;schema version&gt;</c></item>
/// <item><c>&lt;kind&gt; &lt;name&gt; [| &lt;definition&gt;]</c> for anything else: sequences, views, functions, triggers, types, counters.</item>
/// </list>
/// <para>
/// Within a major version the build may add objects and widen them, nothing else. Every object of the baseline must
/// still be there under its name, unchanged or changed only by a widening:
/// </para>
/// <list type="bullet">
/// <item>a column's type may widen: a wider integer (tinyint, smallint, integer, bigint), a longer or unbounded
/// variable-length string or binary (varchar, character varying, nvarchar, varbinary; varchar to text), a numeric with
/// at least as many digits on both sides of the point, or a datetime2, datetimeoffset or time with more fractional
/// digits. Any other type change narrows or reinterprets what the baseline wrote.</item>
/// <item>a NOT NULL column may become nullable, never the reverse; a column without a default may gain one, but a
/// default may not change or go, since the baseline's inserts rely on it. Its other properties may not change.</item>
/// <item>a unique index may be extended by columns the build adds as NOT NULL with a default after its old keys, with the
/// rest of its definition unchanged, as the namespaces migration did: rows the old index accepted still differ in their
/// old keys, and the baseline's rows all take the default, so they still collide where they did. Any other
/// change of an index, including a unique index becoming non-unique, is a change the baseline's queries and conflict
/// handling did not expect.</item>
/// <item>a constraint, or any other object, may not change at all: whether a changed CHECK only loosens is not decided
/// here, so it needs a major version or a change to this check that says why it is safe.</item>
/// <item>the schema version may rise, never fall.</item>
/// </list>
/// <para>
/// What the build adds must also leave the baseline's writes valid: a column added to one of the baseline's tables may
/// not be NOT NULL without a default, unless the database fills it (an identity, generated, computed, autoincrement or
/// rowversion column), and a unique index or a constraint added to one of the baseline's tables may cover only columns
/// the build adds.
/// </para>
/// </remarks>
public static partial class SchemaCompatibility
{
    private static readonly Dictionary<string, int> IntegerRanks = new(StringComparer.Ordinal)
    {
        ["tinyint"] = 1,
        ["smallint"] = 2,
        ["int2"] = 2,
        ["integer"] = 3,
        ["int"] = 3,
        ["int4"] = 3,
        ["bigint"] = 4,
        ["int8"] = 4,
    };

    private static readonly HashSet<string> VariableLength = new(StringComparer.Ordinal) { "varchar", "character varying", "nvarchar", "varbinary", "bit varying" };

    private static readonly HashSet<string> FractionalSeconds = new(StringComparer.Ordinal) { "datetime2", "datetimeoffset", "time" };

    private static readonly HashSet<string> Decimal = new(StringComparer.Ordinal) { "numeric", "decimal" };

    private static readonly string[] FilledBy = ["identity", "generated", "computed", "autoincrement", "rowversion"];

    // The kinds whose names start with their table's.
    private static readonly HashSet<string> TableParts = new(StringComparer.Ordinal) { "column", "index", "constraint", "trigger" };

    /// <summary>
    /// Every way the build's schema breaks the baseline's, one readable line each, naming the object; empty when the build
    /// only adds or widens.
    /// </summary>
    public static IReadOnlyList<string> Violations(IEnumerable<string> baseline, IEnumerable<string> build)
    {
        var before = Index(baseline, nameof(baseline));
        var after = Index(build, nameof(build));
        var baselineTables = before.Values.Where(i => i.Kind == "table").Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        var addedColumns = after.Values
            .Where(i => i.Kind == "column" && !before.ContainsKey(KeyOf(i)))
            .Select(i => i.Name)
            .ToHashSet(StringComparer.Ordinal);
        var filledColumns = after.Values
            .Where(i => i.Kind == "column" && addedColumns.Contains(i.Name) && i.Fields[1] == "not null" && (i.Fields[2] != "no default" || FilledByDatabase(i)))
            .Select(i => i.Name)
            .ToHashSet(StringComparer.Ordinal);
        var droppedTables = baselineTables.Where(t => !after.ContainsKey($"table {t}")).ToHashSet(StringComparer.Ordinal);
        var violations = new List<string>();

        foreach (var old in before.Values)
        {
            if (old.Kind == "version")
            {
                var version = after.Values.FirstOrDefault(i => i.Kind == "version");
                if (version.Kind is null || VersionOf(version) < VersionOf(old))
                {
                    violations.Add($"lowers the schema version from {old.Name} to {(version.Kind is null ? "none" : version.Name)}");
                }

                continue;
            }

            if (!after.TryGetValue(KeyOf(old), out var now))
            {
                // A dropped table is one violation, not one more for each of its columns, indexes and constraints.
                if (old.Kind == "table" || !TableParts.Contains(old.Kind) || !droppedTables.Contains(TableOf(old.Name)))
                {
                    violations.Add($"drops {old.Kind} {old.Name}");
                }

                continue;
            }

            violations.AddRange(old.Kind switch
            {
                "column" => ColumnChanges(old, now),
                "index" => IndexChanges(old, now, filledColumns),
                _ => old.Fields.SequenceEqual(now.Fields, StringComparer.Ordinal)
                    ? []
                    : [$"changes {old.Kind} {old.Name} from \"{string.Join(" | ", old.Fields)}\" to \"{string.Join(" | ", now.Fields)}\""],
            });
        }

        foreach (var added in after.Values.Where(i => !before.ContainsKey(KeyOf(i)) && baselineTables.Contains(TableOf(i.Name))))
        {
            switch (added.Kind)
            {
                case "column" when added.Fields[1] == "not null" && added.Fields[2] == "no default"
                    && !FilledByDatabase(added):
                    violations.Add($"adds column {added.Name} as NOT NULL without a default, which the baseline's inserts leave empty");
                    break;
                case "index" when added.Fields[0] == "unique" && !OnlyAdded(TableOf(added.Name), added.Fields[1], addedColumns):
                    violations.Add($"adds unique index {added.Name} over columns the baseline writes ({added.Fields[1]}), which may refuse the baseline's rows");
                    break;
                case "constraint" when !OnlyAdded(TableOf(added.Name), added.Fields[0], addedColumns):
                    violations.Add($"adds constraint {added.Name} over columns the baseline writes ({added.Fields[0]}), which may refuse the baseline's rows");
                    break;
            }
        }

        return violations;
    }

    /// <summary>
    /// Whether a column of type <paramref name="from"/> may become <paramref name="to"/> within a major version: the same
    /// type, or one that holds every value of it, as the type's remarks list.
    /// </summary>
    public static bool Widens(string from, string to)
    {
        from = from.Trim().ToLowerInvariant();
        to = to.Trim().ToLowerInvariant();
        if (from == to)
        {
            return true;
        }

        if (IntegerRanks.TryGetValue(from, out var fromRank) && IntegerRanks.TryGetValue(to, out var toRank))
        {
            return toRank >= fromRank;
        }

        var (fromName, fromArguments) = Parse(from);
        var (toName, toArguments) = Parse(to);
        if (VariableLength.Contains(fromName) && fromArguments.Length == 1)
        {
            var unbounded = toName == fromName && (toArguments.Length == 0 || toArguments is ["max"]);
            var stringToText = toName == "text" && fromName is "varchar" or "character varying";
            return unbounded || stringToText || (toName == fromName && toArguments.Length == 1 && fromArguments[0] != "max"
                && Number(toArguments[0]) >= Number(fromArguments[0]));
        }

        if (Decimal.Contains(fromName) && toName == fromName && fromArguments.Length == 2 && toArguments.Length == 2)
        {
            var (fromPrecision, fromScale) = (Number(fromArguments[0]), Number(fromArguments[1]));
            var (toPrecision, toScale) = (Number(toArguments[0]), Number(toArguments[1]));
            return toScale >= fromScale && toPrecision - toScale >= fromPrecision - fromScale;
        }

        return FractionalSeconds.Contains(fromName) && toName == fromName && fromArguments.Length == 1 && toArguments.Length == 1
            && Number(toArguments[0]) >= Number(fromArguments[0]);
    }

    /// <summary>
    /// The migration scripts of one store at the baseline commit, in version order, with their <c>{schema}</c> or
    /// <c>{prefix}</c> placeholders as the files hold them: <paramref name="directory"/> is the store's Migrations folder,
    /// relative to the repository's root.
    /// </summary>
    public static IReadOnlyList<(int Version, string Template)> BaselineMigrations(ReleaseBaseline baseline, string directory)
    {
        var migrations = baseline.ListFiles(directory)
            .Where(p => p.EndsWith(".sql", StringComparison.Ordinal))
            .Select(p => (Version: int.Parse(Path.GetFileName(p)[..4], NumberStyles.None, CultureInfo.InvariantCulture), Template: baseline.ReadFile(p).ReplaceLineEndings("\n")))
            .OrderBy(m => m.Version)
            .ToList();
        if (migrations.Count == 0 || !migrations.Select(m => m.Version).SequenceEqual(Enumerable.Range(1, migrations.Count)))
        {
            throw new InvalidDataException(
                $"The baseline {baseline.Reference} holds migrations numbered {string.Join(", ", migrations.Select(m => m.Version))} in {directory}, not 1 to n.");
        }

        return migrations;
    }

    private static IEnumerable<string> ColumnChanges(Item old, Item now)
    {
        if (!Widens(old.Fields[0], now.Fields[0]))
        {
            yield return $"changes the type of column {old.Name} from {old.Fields[0]} to {now.Fields[0]}, which is no widening";
        }

        if (old.Fields[1] == "null" && now.Fields[1] == "not null")
        {
            yield return $"makes column {old.Name} NOT NULL";
        }

        if (old.Fields[2] != now.Fields[2] && old.Fields[2] != "no default")
        {
            yield return now.Fields[2] == "no default"
                ? $"removes the {old.Fields[2]} of column {old.Name}"
                : $"changes the {old.Fields[2]} of column {old.Name} to {now.Fields[2]}";
        }

        var oldOther = old.Fields.Length > 3 ? old.Fields[3] : "";
        var nowOther = now.Fields.Length > 3 ? now.Fields[3] : "";
        if (oldOther != nowOther)
        {
            yield return $"changes the other properties of column {old.Name} from \"{oldOther}\" to \"{nowOther}\"";
        }
    }

    private static bool FilledByDatabase(Item column) =>
        column.Fields.Length > 3 && FilledBy.Any(f => column.Fields[3].Contains(f, StringComparison.OrdinalIgnoreCase));

    // A unique index extended only by added columns that every row, the baseline's too, fills.
    private static IEnumerable<string> IndexChanges(Item old, Item now, HashSet<string> filledColumns)
    {
        if (old.Fields.SequenceEqual(now.Fields, StringComparer.Ordinal))
        {
            yield break;
        }

        var extended = old.Fields[0] == "unique" && now.Fields[0] == "unique"
            && old.Fields[2] == now.Fields[2]
            && now.Fields[1].StartsWith(old.Fields[1] + ", ", StringComparison.Ordinal)
            && OnlyAdded(TableOf(old.Name), now.Fields[1][(old.Fields[1].Length + 2)..], filledColumns);
        if (!extended)
        {
            yield return $"changes index {old.Name} from \"{string.Join(" | ", old.Fields)}\" to \"{string.Join(" | ", now.Fields)}\"";
        }
    }

    // Whether every key or column of a list is a column the build adds to the table; an expression never is.
    private static bool OnlyAdded(string table, string columns, HashSet<string> addedColumns)
    {
        var names = SplitTopLevel(columns);
        return names.Count > 0 && names.All(c => addedColumns.Contains($"{table}.{FirstWord(c).Trim('"', '[', ']')}"));
    }

    private static List<string> SplitTopLevel(string list)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            depth += list[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (list[i] == ',' && depth == 0)
            {
                parts.Add(list[start..i].Trim());
                start = i + 1;
            }
        }

        parts.Add(list[start..].Trim());
        return parts.Where(p => p.Length > 0).ToList();
    }

    private static string FirstWord(string key) => key.Contains('(', StringComparison.Ordinal) ? "" : key.Split(' ', 2)[0];

    private static string TableOf(string name) => name.Split('.', 2)[0];

    private static string KeyOf(Item item) => $"{item.Kind} {item.Name}";

    // A line's kind, its name, and the fields after it; a column, index or constraint line must have all its fields.
    private static Item ParseLine(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0)
        {
            throw new InvalidDataException($"\"{line}\" is no schema line: it needs a kind and a name.");
        }

        var parts = line[(space + 1)..].Split(" | ");
        Item item = (line[..space], parts[0], parts[1..]);
        var needed = item.Kind switch { "column" => 3, "index" => 3, "constraint" => 2, _ => 0 };
        if (item.Fields.Length < needed || (item.Kind is "column" or "index" or "constraint" && !item.Name.Contains('.', StringComparison.Ordinal)))
        {
            throw new InvalidDataException($"\"{line}\" is no {item.Kind} line: it needs <table>.<name> and {needed} fields.");
        }

        return item;
    }

    private static int VersionOf(Item version) => int.Parse(version.Name, NumberStyles.None, CultureInfo.InvariantCulture);

    private static (string Name, string[] Arguments) Parse(string type)
    {
        var match = TypeWithArguments().Match(type);
        return match.Success
            ? (match.Groups["name"].Value.Trim(), match.Groups["arguments"].Value.Split(',', StringSplitOptions.TrimEntries))
            : (type, []);
    }

    private static long Number(string argument) =>
        argument == "max" ? long.MaxValue : long.Parse(argument, NumberStyles.None, CultureInfo.InvariantCulture);

    private static Dictionary<string, Item> Index(IEnumerable<string> lines, string which)
    {
        var items = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var item = ParseLine(line);
            if (!items.TryAdd(KeyOf(item), item))
            {
                throw new InvalidDataException($"The {which} schema has two lines for {KeyOf(item)}.");
            }
        }

        return items;
    }

    [GeneratedRegex(@"^(?<name>[a-z0-9_ ]+?)\s*\((?<arguments>[^()]*)\)$")]
    private static partial Regex TypeWithArguments();
}
