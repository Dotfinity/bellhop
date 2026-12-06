using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// Checks the option reference page against the options types. A level-2 heading whose text ends with a code span opens
/// the section of the type it names; any other level-2 heading opens a section of no type, and deeper headings open
/// none. In a type's section each table row is <c>| `Option` | Default | When to change it |</c>: the option's name as a
/// code span, a Default cell whose first code span is the code's default (<see cref="TryFormat"/>), and a statement.
/// Fenced code blocks are not read.
/// </summary>
internal static partial class OptionReference
{
    // A dash alone says nothing about when to change the option.
    private static readonly string[] _noStatement = ["", "-", "\u2013", "\u2014"];

    /// <summary>
    /// The options types of <paramref name="assemblies"/>: every public, non-abstract, non-generic class whose name ends
    /// with Options, ordered by full name.
    /// </summary>
    public static IReadOnlyList<Type> Types(IEnumerable<Assembly> assemblies) =>
        [.. assemblies.SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters && type.Name.EndsWith("Options", StringComparison.Ordinal))
            .OrderBy(type => type.FullName, StringComparer.Ordinal)];

    /// <summary>The options of <paramref name="type"/>: its public instance properties with a public getter and a public set or init.</summary>
    public static IReadOnlyList<PropertyInfo> Options(Type type) =>
        [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0 && property.GetMethod is { IsPublic: true } && property.SetMethod is { IsPublic: true })];

    /// <summary>
    /// How the page shows a default: null as <c>null</c>, a string as its text (an empty one as <c>""</c>), a bool as
    /// <c>true</c> or <c>false</c>, a TimeSpan in the constant format, a number in the invariant culture, an enum value
    /// by its name, and an empty collection as <c>[]</c>, or <c>{}</c> for a dictionary. Anything else cannot be
    /// formatted, so a new kind of default makes the check ask how the page should show it.
    /// </summary>
    public static bool TryFormat(object? value, [NotNullWhen(true)] out string? text)
    {
        text = value switch
        {
            null => "null",
            "" => "\"\"",
            string s => s,
            bool b => b ? "true" : "false",
            TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
            sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            Enum e => Enum.GetName(e.GetType(), e),
            IEnumerable collection when !collection.Cast<object?>().Any() => IsDictionary(collection.GetType()) ? "{}" : "[]",
            _ => null,
        };
        return text is not null;
    }

    /// <summary>Every problem with the page, each naming the page and, where there is one, the line; empty when the page is true.</summary>
    /// <param name="page">The page's path, for the messages.</param>
    /// <param name="markdown">The page's text.</param>
    /// <param name="types">The options types the page must list.</param>
    public static IReadOnlyList<string> Check(string page, string markdown, IReadOnlyList<Type> types)
    {
        var problems = new List<string>();
        var known = KnownTypes(page, types, problems);
        var defaults = known.Values.ToDictionary(type => type, type => Defaults(page, type, problems));
        var sections = new Dictionary<Type, int>();
        var rows = new Dictionary<(Type, string), int>();
        foreach (var entry in Read(markdown))
        {
            switch (entry)
            {
                case Heading { Name: { } name } heading when !known.ContainsKey(name):
                    problems.Add(
                        $"{page}:{heading.Line}: the section's heading names `{name}`, which is not an options type " +
                        $"({string.Join(", ", known.Keys)}); name one, or end the heading without a code span.");
                    break;
                case Heading { Name: { } name } heading when !sections.TryAdd(known[name], heading.Line):
                    problems.Add($"{page}:{heading.Line}: a second section of {name} (the first is on line {sections[known[name]]}); keep one.");
                    break;
                case Row row:
                    CheckRow(page, row, known, defaults, rows, problems);
                    break;
            }
        }

        foreach (var type in known.Values)
        {
            if (!sections.TryGetValue(type, out var sectionLine))
            {
                problems.Add(
                    $"{page}: {type.Name} (package {type.Assembly.GetName().Name}) has no section; add a level-2 heading that ends with " +
                    $"`{type.Name}`, and a row for each of its options.");
                continue;
            }

            foreach (var (name, value) in defaults[type].Where(option => !rows.ContainsKey((type, option.Key))))
            {
                problems.Add(
                    $"{page}:{sectionLine}: {type.Name}.{name} has no row in the section of {type.Name}; add " +
                    $"| `{name}` | `{value ?? "?"}` | <when to change it> |.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The sections and rows missing from the page, ready to paste: a section for each type with none, and the rows
    /// missing from each type's section, each with the code's default and an empty statement. Empty when none is missing.
    /// </summary>
    public static string Skeleton(string markdown, IReadOnlyList<Type> types)
    {
        var entries = Read(markdown).ToList();
        var text = new StringBuilder();
        foreach (var type in types)
        {
            var section = entries.OfType<Heading>().FirstOrDefault(heading => heading.Name == type.Name);
            var listed = entries.OfType<Row>().Where(row => row.Section?.Name == type.Name)
                .Select(row => OptionName(row.Cells[0])).ToHashSet(StringComparer.Ordinal);
            // Check reports a default that cannot be read or formatted; the skeleton shows it as ?.
            var defaults = Defaults(string.Empty, type, []);
            var missing = defaults.Keys.Where(option => !listed.Contains(option)).ToList();
            if (missing.Count == 0)
            {
                continue;
            }

            text.Append(CultureInfo.InvariantCulture, $"{(text.Length > 0 ? "\n" : string.Empty)}## `{type.Name}`\n\n");
            if (section is null)
            {
                text.Append(CultureInfo.InvariantCulture, $"Package {type.Assembly.GetName().Name}.\n\n");
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture, $"<!-- the rows missing from the section of {type.Name} on line {section.Line} -->\n\n");
            }

            text.Append("| Option | Default | When to change it |\n|---|---|---|\n");
            foreach (var option in missing)
            {
                text.Append(CultureInfo.InvariantCulture, $"| `{option}` | `{defaults[option] ?? "?"}` |  |\n");
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The options types the page lists, in page order: each section's type name and line, the configuration section its
    /// prose says the type is read from (the first <c>read from the `...` configuration section</c>; null when it says
    /// none), and the option names its rows give.
    /// </summary>
    public static IReadOnlyList<ListedType> Listed(string markdown)
    {
        var entries = Read(markdown).ToList();
        return [.. entries.OfType<Heading>().Where(heading => heading.Name is not null).Select(heading => new ListedType(
            heading.Name!,
            heading.Line,
            entries.OfType<Prose>().Where(prose => prose.Section == heading)
                .Select(prose => ConfigurationSectionPattern().Match(prose.Text))
                .FirstOrDefault(match => match.Success)?.Groups["section"].Value,
            [.. entries.OfType<Row>().Where(row => row.Section == heading).Select(row => OptionName(row.Cells[0])).OfType<string>()]))];
    }

    private static void CheckRow(
        string page,
        Row row,
        Dictionary<string, Type> known,
        Dictionary<Type, Dictionary<string, string?>> defaults,
        Dictionary<(Type, string), int> rows,
        List<string> problems)
    {
        if (row.Section?.Name is null)
        {
            problems.Add(
                $"{page}:{row.Line}: a table row in a section that names no options type " +
                (row.Section is null ? "(it is above every level-2 heading)" : $"(the heading on line {row.Section.Line} does not end with a code span)") +
                "; move it to its type's section.");
            return;
        }

        // A heading naming no options type is reported once, not once for each of its rows.
        if (!known.TryGetValue(row.Section.Name, out var type))
        {
            return;
        }

        if (row.Cells.Count != 3)
        {
            problems.Add($"{page}:{row.Line}: the row has {row.Cells.Count} cells, not 3 (Option, Default, When to change it); escape a | inside a cell as \\|.");
            return;
        }

        if (OptionName(row.Cells[0]) is not { } name)
        {
            problems.Add($"{page}:{row.Line}: the row's Option cell \"{row.Cells[0]}\" is not a single code span holding an option's name.");
            return;
        }

        if (!defaults[type].TryGetValue(name, out var expected))
        {
            problems.Add(
                $"{page}:{row.Line}: the row names `{name}`, which is not an option of {type.Name} (a public instance property with a " +
                "public get and a public set or init); fix the name or remove the row.");
            return;
        }

        if (!rows.TryAdd((type, name), row.Line))
        {
            problems.Add($"{page}:{row.Line}: a second row for {type.Name}.{name} (the first is on line {rows[(type, name)]}); keep one.");
            return;
        }

        if (CodeSpanPattern().Match(row.Cells[1]) is not { Success: true } span)
        {
            problems.Add(
                $"{page}:{row.Line}: the Default cell of {type.Name}.{name} has no code span; " +
                (expected is null ? "start it with the default as a code span." : $"start it with `{expected}`, the code's default."));
        }
        else if (expected is not null && span.Groups["text"].Value != expected)
        {
            problems.Add(
                $"{page}:{row.Line}: the default of {type.Name}.{name} is `{span.Groups["text"].Value}` on the page but `{expected}` in the code; " +
                $"start its Default cell with `{expected}`.");
        }

        if (_noStatement.Contains(row.Cells[2], StringComparer.Ordinal))
        {
            problems.Add($"{page}:{row.Line}: {type.Name}.{name} has no statement of when to change it; write one in its When to change it cell.");
        }
    }

    // The types by simple name, the one a section's heading gives; a name two types share cannot be told apart.
    private static Dictionary<string, Type> KnownTypes(string page, IReadOnlyList<Type> types, List<string> problems)
    {
        var known = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var group in types.GroupBy(type => type.Name, StringComparer.Ordinal))
        {
            if (group.Count() > 1)
            {
                problems.Add($"{page}: two options types are named {group.Key} ({string.Join(", ", group.Select(type => type.FullName))}); the page cannot tell their sections apart.");
            }

            known[group.Key] = group.First();
        }

        return known;
    }

    // The type's options by name, each with its default as the page shows it, or null when it cannot be read or formatted.
    private static Dictionary<string, string?> Defaults(string page, Type type, List<string> problems)
    {
        object? instance;
        try
        {
            instance = Activator.CreateInstance(type);
        }
        catch (Exception exception) when (exception is MissingMethodException or TargetInvocationException)
        {
            problems.Add($"{page}: {type.Name} cannot be created with no arguments, so its defaults cannot be read: {exception.Message}");
            return Options(type).ToDictionary(option => option.Name, _ => (string?)null, StringComparer.Ordinal);
        }

        var defaults = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var option in Options(type))
        {
            var value = option.GetValue(instance);
            defaults[option.Name] = TryFormat(value, out var text) ? text : null;
            if (text is null)
            {
                problems.Add(
                    $"{page}: the default of {type.Name}.{option.Name}, {value} ({value?.GetType().Name}), is of a kind the check cannot " +
                    "format; decide how the page shows it and teach OptionReference.TryFormat.");
            }
        }

        return defaults;
    }

    // The page's level-2 headings and table rows, in page order, each row with the section it is in.
    private static IEnumerable<Entry> Read(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var fenced = false;
        Heading? section = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (fenced)
            {
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                var name = HeadingTypePattern().Match(line);
                section = new Heading(i + 1, name.Success ? name.Groups["name"].Value : null);
                yield return section;
            }
            else if (line.StartsWith('|'))
            {
                if (Cells(line) is var cells && !IsHeaderOrSeparator(cells))
                {
                    yield return new Row(i + 1, section, cells);
                }
            }
            else if (line.Length > 0)
            {
                yield return new Prose(i + 1, section, line);
            }
        }
    }

    // A header row's first cell holds no code span; a separator's cells are all dashes, with optional alignment colons.
    private static bool IsHeaderOrSeparator(List<string> cells) =>
        !cells[0].Contains('`', StringComparison.Ordinal) || cells.All(cell => SeparatorPattern().IsMatch(cell));

    private static List<string> Cells(string row)
    {
        var inner = row[1..];
        if (inner.EndsWith('|') && !inner.EndsWith("\\|", StringComparison.Ordinal))
        {
            inner = inner[..^1];
        }

        return [.. CellBorderPattern().Split(inner).Select(cell => cell.Trim())];
    }

    private static string? OptionName(string cell) => OptionCellPattern().Match(cell) is { Success: true } match ? match.Groups["name"].Value : null;

    private static bool IsDictionary(Type type) =>
        typeof(IDictionary).IsAssignableFrom(type) || type.GetInterfaces().Any(contract => contract.IsGenericType &&
            (contract.GetGenericTypeDefinition() == typeof(IDictionary<,>) || contract.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)));

    [GeneratedRegex("`(?<name>[^`]+)`$")]
    private static partial Regex HeadingTypePattern();

    [GeneratedRegex("^`(?<name>[^`]+)`$")]
    private static partial Regex OptionCellPattern();

    [GeneratedRegex("`(?<text>[^`]*)`")]
    private static partial Regex CodeSpanPattern();

    [GeneratedRegex("^:?-+:?$")]
    private static partial Regex SeparatorPattern();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex CellBorderPattern();

    [GeneratedRegex("read from the `(?<section>[^`]+)` configuration section")]
    private static partial Regex ConfigurationSectionPattern();

    private abstract record Entry(int Line);

    private sealed record Heading(int Line, string? Name) : Entry(Line);

    private sealed record Row(int Line, Heading? Section, List<string> Cells) : Entry(Line);

    private sealed record Prose(int Line, Heading? Section, string Text) : Entry(Line);
}
