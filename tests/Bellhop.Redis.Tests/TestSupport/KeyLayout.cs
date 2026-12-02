using System.Globalization;
using System.Text.RegularExpressions;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The key layout as docs/redis-key-layout.md documents it, read from its one table (Pattern, Type, Score or value,
/// Written by) and its "Layout version N" line, so the tests check the server's keys against the document itself.
/// </summary>
internal sealed class KeyLayout
{
    private const string Header = "| Pattern | Type | Score or value | Written by |";

    private KeyLayout(int version, IReadOnlyList<KeyPattern> patterns)
    {
        Version = version;
        Patterns = patterns;
    }

    /// <summary>The layout as the repository's document gives it.</summary>
    public static KeyLayout Document { get; } = Parse(File.ReadAllText(RepositoryFiles.KeyLayoutDocument));

    /// <summary>The layout version the document carries.</summary>
    public int Version { get; }

    public IReadOnlyList<KeyPattern> Patterns { get; }

    /// <summary>The row of the unique keys, the only keys written with SET NX PX by the job lifecycle.</summary>
    public KeyPattern UniqueKey => Patterns.Single(p => p.Pattern.EndsWith(":unique:<key>", StringComparison.Ordinal));

    /// <summary>The row of the concurrency counters, which only scripts change.</summary>
    public KeyPattern ConcurrencyCounter => Patterns.Single(p => p.Pattern.EndsWith(":concurrency:<key>", StringComparison.Ordinal));

    /// <summary>Reads the document's text.</summary>
    /// <exception cref="InvalidDataException">The document has no version line or no table, or a row cannot be read.</exception>
    public static KeyLayout Parse(string markdown)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var versionLine = lines.Select(l => Regex.Match(l, @"^\*\*Layout version (\d+)\*\*$")).FirstOrDefault(m => m.Success)
            ?? throw new InvalidDataException("The key-layout document has no \"**Layout version N**\" line.");
        var header = Array.FindIndex(lines, l => l.Trim() == Header);
        if (header < 0)
        {
            throw new InvalidDataException($"The key-layout document has no table with the header {Header}.");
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

        return new KeyLayout(int.Parse(versionLine.Groups[1].Value, CultureInfo.InvariantCulture), patterns);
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
