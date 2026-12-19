using Bellhop.Docs.Tests.TestSupport;

namespace Bellhop.Docs.Tests.Pages;

/// <summary>
/// The snippet check itself, on pages and sources in memory: each kind of drift it exists to catch makes it report a
/// problem, so the check of the real pages cannot pass by finding nothing.
/// </summary>
public sealed class DocSnippetsTests
{
    // Built from escaped lines, not a raw literal: a line of this file starting with a region directive would count as a
    // region of the docs tests that no page shows.
    private const string _source =
        "namespace Sample;\n\npublic static class Greeter\n{\n    public static string Greet(string name)\n    {\n" +
        "        #region greet\n        var greeting = $\"Hello, {name}\";\n\n        return greeting;\n        #endregion\n    }\n}\n";

    private static readonly Dictionary<string, string> _files = new(StringComparer.Ordinal)
    {
        ["docs/snippets/Greeter.cs"] = _source,
        ["docs/snippets/Twice.cs"] = "#region a\nx\n#endregion\n#region a\ny\n#endregion\n",
        ["src/Greeter.cs"] = _source,
        ["docs/snippets/Greeter.txt"] = _source,
    };

    private const string _greet = "<!-- snippet: docs/snippets/Greeter.cs#greet -->";

    private static IReadOnlyList<string> Check(string markdown) =>
        DocSnippets.Check("page.md", markdown, path => _files.GetValueOrDefault(path));

    private static string Page(string marker, string block) => $"# Title\n\nText.\n\n{marker}\n```csharp\n{block}\n```\n\nMore text.\n";

    [Theory]
    [Trait("Req", "NFR-28")]
    [InlineData("a changed line", "page.md:6: the block differs from docs/snippets/Greeter.cs#greet at its line 1.")]
    [InlineData("a dropped blank line", "page.md:6: the block differs from docs/snippets/Greeter.cs#greet at its line 2.")]
    [InlineData("an added line", "page.md:6: the block differs from docs/snippets/Greeter.cs#greet at its line 4.")]
    [InlineData("another indent", "page.md:6: the block differs from docs/snippets/Greeter.cs#greet at its line 1.")]
    [InlineData("a C# block with no marker", "page.md:3: the ```csharp block names no source.")]
    [InlineData("cs for csharp", "page.md:3: the ```cs block: use csharp")]
    [InlineData("C# for csharp", "page.md:3: the ```C# block: use csharp")]
    [InlineData("csharp-script", "page.md:1: the ```csharp-script block's language is not one the docs allow")]
    [InlineData("attributes after csharp", "page.md:1: the ```csharp block names no source.")]
    [InlineData("a tilde fence", "page.md:1: a ~~~ fence")]
    [InlineData("a four-backtick fence", "page.md:1: a fence of four or more backticks")]
    [InlineData("a fence in a blockquote", "page.md:1: a fence inside a blockquote")]
    [InlineData("a source that is not C#", "page.md:6: the block's source docs/snippets/Greeter.txt is not a .cs file")]
    [InlineData("a source outside the docs and tests", "page.md:6: the block's source docs/snippets/../../src/Greeter.cs is not a .cs file")]
    [InlineData("a missing source", "page.md:6: the block's source docs/snippets/Missing.cs does not exist.")]
    [InlineData("a missing region", "page.md:6: the block's source docs/snippets/Greeter.cs#unknown cannot be read")]
    [InlineData("a region twice in its file", "page.md:6: the block's source docs/snippets/Twice.cs#a cannot be read")]
    [InlineData("JSON that does not parse", "page.md:3: the JSON block does not parse")]
    [InlineData("a fence never closed", "The fence on line 2 is never closed.")]
    public void EachKindOfDriftOrBypass_IsReported(string drift, string expected) =>
        Check(Markdown(drift)).Should().Contain(problem => problem.Contains(expected, StringComparison.Ordinal), drift);

    [Fact]
    [Trait("Req", "NFR-28")]
    public void Regions_ListsEveryRegionOfAFile()
    {
        DocSnippets.Regions(_source + "\n#region second\n#endregion\n").Should().Equal("greet", "second");
    }

    private static string Markdown(string drift) => drift switch
    {
        "a changed line" => Page(_greet, "var greeting = $\"Hi, {name}\";\n\nreturn greeting;"),
        "a dropped blank line" => Page(_greet, "var greeting = $\"Hello, {name}\";\nreturn greeting;"),
        "an added line" => Page(_greet, "var greeting = $\"Hello, {name}\";\n\nreturn greeting;\n// added"),
        "another indent" => Page(_greet, "    var greeting = $\"Hello, {name}\";\n\n    return greeting;"),
        "a C# block with no marker" => "# Title\n\n```csharp\nvar x = 1;\n```\n",
        "cs for csharp" => "# Title\n\n```cs\nvar x = 1;\n```\n",
        "C# for csharp" => "# Title\n\n```C#\nvar x = 1;\n```\n",
        "csharp-script" => "```csharp-script\nx\n```\n",
        "attributes after csharp" => "```csharp{.wide}\nvar x = 1;\n```\n",
        "a tilde fence" => "~~~csharp\nvar x = 1;\n~~~\n",
        "a four-backtick fence" => "````csharp\nvar x = 1;\n````\n",
        "a fence in a blockquote" => "> ```csharp\n> var x = 1;\n> ```\n",
        "a source that is not C#" => Page("<!-- snippet: docs/snippets/Greeter.txt -->", _source.TrimEnd('\n')),
        "a source outside the docs and tests" => Page("<!-- snippet: docs/snippets/../../src/Greeter.cs -->", _source.TrimEnd('\n')),
        "a missing source" => Page("<!-- snippet: docs/snippets/Missing.cs -->", "x"),
        "a missing region" => Page("<!-- snippet: docs/snippets/Greeter.cs#unknown -->", "x"),
        "a region twice in its file" => Page("<!-- snippet: docs/snippets/Twice.cs#a -->", "x"),
        "JSON that does not parse" => "Settings:\n\n```json\n{ \"Bellhop\": { \"LeaseDuration\": \"00:01:00\", } }\n```\n",
        "a fence never closed" => "<!-- snippet: docs/snippets/Greeter.cs -->\n```csharp\nx\n",
        _ => throw new ArgumentOutOfRangeException(nameof(drift), drift, null),
    };
}
