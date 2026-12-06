using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// Reads a page's fenced code blocks and checks them. A line <c>&lt;!-- snippet: path --&gt;</c> or
/// <c>&lt;!-- snippet: path#region --&gt;</c> right above a <c>```csharp</c> fence says the block is a copy of that file,
/// or of the lines between <c>#region name</c> and the next <c>#endregion</c> in it, dedented. Every C# block must have
/// one, and every JSON block must parse. Only the fences this check reads are allowed: three backticks outside any
/// blockquote, with the language csharp, json, bash or none, so no block can slip past it in another spelling.
/// </summary>
internal static partial class DocSnippets
{
    private static readonly string[] _languages = ["csharp", "json", "bash", ""];
    private static readonly string[] _csharpSpellings = ["csharp", "cs", "c#"];
    private static readonly char[] _languageEnd = [' ', '\t', '{', ','];

    /// <summary>The blocks of <paramref name="markdown"/>, in page order.</summary>
    /// <exception cref="FormatException">A fence is never closed.</exception>
    public static IReadOnlyList<Block> ReadBlocks(string markdown)
    {
        var lines = Lines(markdown);
        var blocks = new List<Block>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!IsFence(lines[i]))
            {
                continue;
            }

            var end = Array.FindIndex(lines, i + 1, IsFence);
            if (end < 0)
            {
                throw new FormatException($"The fence on line {i + 1} is never closed.");
            }

            var marker = i > 0 ? MarkerPattern().Match(lines[i - 1]) : Match.Empty;
            blocks.Add(new Block(
                i + 1,
                Language(lines[i]),
                string.Join('\n', lines[(i + 1)..end]),
                marker.Success ? new Marker(marker.Groups["path"].Value, marker.Groups["region"].Success ? marker.Groups["region"].Value : null) : null));
            i = end;
        }

        return blocks;
    }

    /// <summary>
    /// Every problem with the page's blocks, each naming the page and line; empty when every block is true.
    /// </summary>
    /// <param name="page">The page's path, for the messages.</param>
    /// <param name="markdown">The page's text.</param>
    /// <param name="readSource">Reads a repository-relative file, or null when it does not exist.</param>
    public static IReadOnlyList<string> Check(string page, string markdown, Func<string, string?> readSource)
    {
        var problems = new List<string>();
        var lines = Lines(markdown);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart();
            if (line.StartsWith("~~~", StringComparison.Ordinal))
            {
                problems.Add($"{page}:{i + 1}: a ~~~ fence, which this check does not read; fence code with ```.");
            }
            else if (line.StartsWith("````", StringComparison.Ordinal))
            {
                problems.Add($"{page}:{i + 1}: a fence of four or more backticks, which this check does not read; fence code with ```.");
            }
            else if (line.StartsWith('>') && line.TrimStart('>', ' ', '\t').StartsWith("```", StringComparison.Ordinal))
            {
                problems.Add($"{page}:{i + 1}: a fence inside a blockquote, which this check does not read; put the block outside it.");
            }

            if (MarkerPattern().IsMatch(lines[i]) && (i + 1 >= lines.Length || !lines[i + 1].StartsWith("```csharp", StringComparison.Ordinal)))
            {
                problems.Add($"{page}:{i + 1}: the snippet marker is not followed by a ```csharp fence on the next line.");
            }
        }

        IReadOnlyList<Block> blocks;
        try
        {
            blocks = ReadBlocks(markdown);
        }
        catch (FormatException exception)
        {
            return [.. problems, $"{page}: {exception.Message}"];
        }

        foreach (var block in blocks)
        {
            if (block.Language == "json")
            {
                CheckJson(page, block, problems);
            }
            else if (block.Language == "csharp")
            {
                CheckCSharp(page, block, readSource, problems);
            }
            else if (_csharpSpellings.Contains(block.Language, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"{page}:{block.Line}: the ```{block.Language} block: use csharp, the one C# language name this check reads.");
            }
            else if (!_languages.Contains(block.Language, StringComparer.Ordinal))
            {
                problems.Add($"{page}:{block.Line}: the ```{block.Language} block's language is not one the docs allow: csharp, json, bash or none.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The snippet <paramref name="source"/> holds: the whole file, or the region named <paramref name="region"/>,
    /// dedented, with leading and trailing blank lines left out and line endings as <c>\n</c>.
    /// </summary>
    /// <exception cref="FormatException">The region is missing, given more than once, or never ended.</exception>
    public static string Extract(string source, string? region)
    {
        var lines = Lines(source);
        if (region is not null)
        {
            var start = $"#region {region}";
            var starts = Enumerable.Range(0, lines.Length).Where(i => lines[i].Trim() == start).ToList();
            if (starts.Count != 1)
            {
                throw new FormatException(starts.Count == 0
                    ? $"it has no line \"{start}\""
                    : $"it has the line \"{start}\" {starts.Count} times; a region name must be unique in its file");
            }

            var end = Array.FindIndex(lines, starts[0] + 1, line => line.Trim() == "#endregion");
            if (end < 0)
            {
                throw new FormatException($"its region \"{region}\" has no #endregion after it");
            }

            var body = lines[(starts[0] + 1)..end];
            var indent = body.Where(line => line.Trim().Length > 0).Select(line => line.Length - line.TrimStart().Length).DefaultIfEmpty(0).Min();
            lines = [.. body.Select(line => line.Trim().Length > 0 ? line[indent..] : string.Empty)];
        }

        var first = Array.FindIndex(lines, line => line.Trim().Length > 0);
        if (first < 0)
        {
            return string.Empty;
        }

        var last = Array.FindLastIndex(lines, line => line.Trim().Length > 0);
        return string.Join('\n', lines[first..(last + 1)]);
    }

    /// <summary>The names of the regions in a C# file, in file order.</summary>
    public static IReadOnlyList<string> Regions(string source) =>
        [.. Lines(source).Select(line => line.Trim()).Where(line => line.StartsWith("#region ", StringComparison.Ordinal)).Select(line => line["#region ".Length..].Trim())];

    private static void CheckCSharp(string page, Block block, Func<string, string?> readSource, List<string> problems)
    {
        if (block.Marker is not { } marker)
        {
            problems.Add(
                $"{page}:{block.Line}: the ```csharp block names no source. Put the code in a compiled file under " +
                "docs/snippets/ and add <!-- snippet: <path> --> or <!-- snippet: <path>#<region> --> on the line above the fence.");
            return;
        }

        // Only these files are compiled by the build, so a block copied from anywhere else could show code that does not compile.
        if (!marker.Path.EndsWith(".cs", StringComparison.Ordinal) ||
            !(marker.Path.StartsWith("docs/snippets/", StringComparison.Ordinal) || marker.Path.StartsWith("tests/", StringComparison.Ordinal)) ||
            marker.Path.Split('/').Contains(".."))
        {
            problems.Add($"{page}:{block.Line}: the block's source {marker.Path} is not a .cs file under docs/snippets/ or tests/, which the build compiles.");
            return;
        }

        var shown = marker.Region is null ? marker.Path : $"{marker.Path}#{marker.Region}";
        if (readSource(marker.Path) is not { } source)
        {
            problems.Add($"{page}:{block.Line}: the block's source {marker.Path} does not exist.");
            return;
        }

        string expected;
        try
        {
            expected = Extract(source, marker.Region);
        }
        catch (FormatException exception)
        {
            problems.Add($"{page}:{block.Line}: the block's source {shown} cannot be read: {exception.Message}.");
            return;
        }

        if (block.Text != expected)
        {
            problems.Add(
                $"{page}:{block.Line}: the block differs from {shown} at its line {FirstDifference(block.Text, expected)}. " +
                $"Replace the block with:\n```csharp\n{expected}\n```");
        }
    }

    private static void CheckJson(string page, Block block, List<string> problems)
    {
        try
        {
            using var document = JsonDocument.Parse(block.Text);
        }
        catch (JsonException exception)
        {
            problems.Add($"{page}:{block.Line}: the JSON block does not parse: {exception.Message}");
        }
    }

    private static int FirstDifference(string actual, string expected)
    {
        var a = actual.Split('\n');
        var e = expected.Split('\n');
        var i = 0;
        while (i < a.Length && i < e.Length && a[i] == e[i])
        {
            i++;
        }

        return i + 1;
    }

    // The info string's first word: what follows the backticks, up to whitespace, an attribute block or a comma.
    private static string Language(string fence) => fence.TrimStart()[3..].Trim().Split(_languageEnd, 2)[0];

    private static bool IsFence(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("```", StringComparison.Ordinal) && !trimmed.StartsWith("````", StringComparison.Ordinal);
    }

    private static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    [GeneratedRegex(@"^<!-- snippet: (?<path>[^#\s]+)(?:#(?<region>\S+))? -->$")]
    private static partial Regex MarkerPattern();

    /// <summary>A fenced block: the line of its opening fence, its language, its text and the marker above it.</summary>
    internal sealed record Block(int Line, string Language, string Text, Marker? Marker);

    /// <summary>A snippet marker: the repository-relative source file, and the region in it, or null for the whole file.</summary>
    internal sealed record Marker(string Path, string? Region);
}
