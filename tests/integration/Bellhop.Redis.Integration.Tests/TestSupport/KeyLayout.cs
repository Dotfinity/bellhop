using System.Globalization;
using System.Text.RegularExpressions;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The key layout as docs/redis-key-layout.md documents it, read from its key table (Pattern, Type, Score or value,
/// Written by) and its "Layout version N" line, so the tests check the server's keys against the document itself; and
/// from its job-hash, channel and migration tables, which the release gate compares with the last release's.
/// </summary>
internal sealed class KeyLayout
{
    private const string _header = "| Pattern | Type | Score or value | Written by |";

    private const string _fieldHeader = "| Field | Value |";

    private const string _channelHeader = "| Channel | Published when |";

    private const string _migrationHeader = "| Version | What it changes | Command |";

    private KeyLayout(
        int version,
        IReadOnlyList<KeyPattern> patterns,
        IReadOnlyList<string> jobHashFields,
        IReadOnlyList<string> channels,
        IReadOnlyList<int> migrationVersions)
    {
        Version = version;
        Patterns = patterns;
        JobHashFields = jobHashFields;
        Channels = channels;
        MigrationVersions = migrationVersions;
    }

    /// <summary>The layout as the repository's document gives it.</summary>
    public static KeyLayout Document { get; } = Parse(File.ReadAllText(RepositoryFiles.KeyLayoutDocument));

    /// <summary>The layout version the document carries.</summary>
    public int Version { get; }

    public IReadOnlyList<KeyPattern> Patterns { get; }

    /// <summary>The fields of the job hash, as its table (Field, Value) writes them in backticks, such as <c>p:&lt;key&gt;</c>.</summary>
    public IReadOnlyList<string> JobHashFields { get; }

    /// <summary>The channels of every channel table (Channel, Published when), each once.</summary>
    public IReadOnlyList<string> Channels { get; }

    /// <summary>The layout versions the "Migrating by hand" table (Version, What it changes, Command) gives a row.</summary>
    public IReadOnlyList<int> MigrationVersions { get; }

    /// <summary>The row of the unique keys, the only keys written with SET NX PX by the job lifecycle.</summary>
    public KeyPattern UniqueKey => Patterns.Single(p => p.Pattern.EndsWith(":unique:<key>", StringComparison.Ordinal));

    /// <summary>The row of the concurrency counters, which only scripts change.</summary>
    public KeyPattern ConcurrencyCounter => Patterns.Single(p => p.Pattern.EndsWith(":concurrency:<key>", StringComparison.Ordinal));

    /// <summary>Reads the document's text; a document without a job-hash, channel or migration table has none of their rows.</summary>
    /// <exception cref="InvalidDataException">The document has no version line or no key table, or a row cannot be read.</exception>
    public static KeyLayout Parse(string markdown)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var versionLine = lines.Select(l => Regex.Match(l, @"^\*\*Layout version (\d+)\*\*$")).FirstOrDefault(m => m.Success)
            ?? throw new InvalidDataException("The key-layout document has no \"**Layout version N**\" line.");
        var header = Array.FindIndex(lines, l => l.Trim() == _header);
        if (header < 0)
        {
            throw new InvalidDataException($"The key-layout document has no table with the header {_header}.");
        }

        var patterns = new List<KeyPattern>();
        foreach (var row in lines.Skip(header + 2).TakeWhile(l => l.StartsWith('|')))
        {
            var cells = row.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length != 4 || !Regex.IsMatch(cells[0], "^`[^`]+`$"))
            {
                throw new InvalidDataException($"The key-layout row \"{row}\" is not a pattern in backticks and three cells.");
            }

            patterns.Add(new KeyPattern(cells[0].Trim('`'), cells[1], cells[2]));
        }

        var fields = Rows(lines, _fieldHeader).SelectMany(cells => Quoted(cells[0])).ToList();
        var channels = Rows(lines, _channelHeader).SelectMany(cells => Quoted(cells[0])).Distinct(StringComparer.Ordinal).ToList();
        var migrations = Rows(lines, _migrationHeader)
            .Select(cells => int.TryParse(cells[0], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
                ? version
                : throw new InvalidDataException($"The key-layout migration row for \"{cells[0]}\" does not start with a layout version."))
            .ToList();
        return new KeyLayout(int.Parse(versionLine.Groups[1].Value, CultureInfo.InvariantCulture), patterns, fields, channels, migrations);
    }

    // The cells of the rows of every table with the header.
    private static IEnumerable<string[]> Rows(string[] lines, string header) =>
        lines.Select((line, index) => (line, index))
            .Where(l => l.line.Trim() == header)
            .SelectMany(l => lines.Skip(l.index + 2).TakeWhile(row => row.StartsWith('|')))
            .Select(row => row.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray());

    // The names a cell writes in backticks, such as `name`, `queue`; a cell without one is not a row of names.
    private static IEnumerable<string> Quoted(string cell)
    {
        var names = Regex.Matches(cell, "`([^`]+)`").Select(m => m.Groups[1].Value).ToList();
        return names.Count > 0 ? names : throw new InvalidDataException($"The key-layout cell \"{cell}\" names nothing in backticks.");
    }

    /// <summary>The rows whose pattern the key, under the prefix, matches.</summary>
    public IReadOnlyList<KeyPattern> Match(string key, string prefix) => [.. Patterns.Where(p => p.ToRegex(prefix).IsMatch(key))];

    /// <summary>
    /// What is wrong with the keys under <paramref name="prefix"/>: a key that matches no row of the document, or none of
    /// the type the server reports for it.
    /// </summary>
    /// <param name="keys">Each key under the prefix with the type the server's TYPE command gives.</param>
    public IReadOnlyList<string> Violations(IEnumerable<(string Key, string Type)> keys, string prefix)
    {
        var violations = new List<string>();
        foreach (var (key, type) in keys)
        {
            var rows = Match(key, prefix);
            if (rows.Count == 0)
            {
                violations.Add($"TECH-56: the key {key} matches no pattern of docs/redis-key-layout.md.");
            }
            else if (!rows.Any(r => r.RedisType == type))
            {
                violations.Add(
                    $"TECH-56: the key {key} is a {type}, but docs/redis-key-layout.md gives {string.Join(" or ", rows.Select(r => $"{r.Type} ({r.Pattern})"))}.");
            }
        }

        return violations;
    }
}
