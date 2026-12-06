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
        ["docs/snippets/Crlf.cs"] = "class A\r\n{\r\n    #region body\r\n    int b;\r\n    #endregion\r\n}\r\n",
        ["docs/snippets/Twice.cs"] = "#region a\nx\n#endregion\n#region a\ny\n#endregion\n",
        ["docs/snippets/Unended.cs"] = "#region a\nx\n",
        ["tests/Sample.Tests/SampleTests.cs"] = "#region test\n[Fact]\n#endregion\n",
        ["src/Greeter.cs"] = _source,
        ["docs/snippets/Greeter.txt"] = _source,
    };

    private static IReadOnlyList<string> Check(string markdown) =>
        DocSnippets.Check("page.md", markdown, path => _files.GetValueOrDefault(path));

    private static string Page(string marker, string block) => $"# Title\n\nText.\n\n{marker}\n```csharp\n{block}\n```\n\nMore text.\n";

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ABlockEqualToItsRegion_Dedented_WithBlankLinesEmptied_HasNoProblem()
    {
        var page = Page("<!-- snippet: docs/snippets/Greeter.cs#greet -->", "var greeting = $\"Hello, {name}\";\n\nreturn greeting;");

        Check(page).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ABlockEqualToItsWholeFile_WithoutTheTrailingNewline_HasNoProblem()
    {
        Check(Page("<!-- snippet: docs/snippets/Greeter.cs -->", _source.TrimEnd('\n'))).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ABlockFromARegionOfATestFile_HasNoProblem()
    {
        Check(Page("<!-- snippet: tests/Sample.Tests/SampleTests.cs#test -->", "[Fact]")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("var greeting = $\"Hi, {name}\";\n\nreturn greeting;", 1)]
    [InlineData("var greeting = $\"Hello, {name}\";\nreturn greeting;", 2)]
    [InlineData("var greeting = $\"Hello, {name}\";\n\nreturn greeting;\n// added", 4)]
    [InlineData("    var greeting = $\"Hello, {name}\";\n\n    return greeting;", 1)]
    [Trait("Req", "NFR-28")]
    public void ABlockThatDiffersFromItsRegion_IsReported_WithItsPageLineAndTheExpectedText(string block, int differsAt)
    {
        var problems = Check(Page("<!-- snippet: docs/snippets/Greeter.cs#greet -->", block));

        problems.Should().ContainSingle().Which.Should()
            .StartWith($"page.md:6: the block differs from docs/snippets/Greeter.cs#greet at its line {differsAt}.")
            .And.EndWith("```csharp\nvar greeting = $\"Hello, {name}\";\n\nreturn greeting;\n```", "the expected text is given ready to paste");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ACSharpBlockWithNoMarker_IsReported_NamingThePageAndLine()
    {
        Check("# Title\n\n```csharp\nvar x = 1;\n```\n").Should().Equal("page.md:3: the ```csharp block names no source. Put the code in a " +
            "compiled file under docs/snippets/ and add <!-- snippet: <path> --> or <!-- snippet: <path>#<region> --> on the line above the fence.");
    }

    [Theory]
    [InlineData("cs")]
    [InlineData("c#")]
    [InlineData("C#")]
    [InlineData("CSharp")]
    [Trait("Req", "NFR-28")]
    public void ACSharpBlockSpelledOtherwise_IsReported_SayingToUseCsharp(string language)
    {
        Check($"# Title\n\n```{language}\nvar x = 1;\n```\n")
            .Should().Equal($"page.md:3: the ```{language} block: use csharp, the one C# language name this check reads.");
    }

    [Theory]
    [InlineData("python")]
    [InlineData("sql")]
    [InlineData("Bash")]
    [InlineData("csharp-script")]
    [Trait("Req", "NFR-28")]
    public void ABlockInALanguageNotAllowed_IsReported(string language)
    {
        Check($"```{language}\nx\n```\n")
            .Should().Equal($"page.md:1: the ```{language} block's language is not one the docs allow: csharp, json, bash or none.");
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("")]
    [InlineData("bash title=\"run it\"")]
    [InlineData("bash{.wide}")]
    [InlineData("bash,linenos")]
    [Trait("Req", "NFR-28")]
    public void BashAndPlainBlocks_NeedNoMarker_WhateverFollowsTheirLanguage(string info)
    {
        Check($"```{info}\ndotnet test\n```\n").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void TheLanguage_IsTheInfoStringsFirstWord_SoAttributesCannotHideACSharpBlock()
    {
        Check("```csharp{.wide}\nvar x = 1;\n```\n").Should().ContainSingle().Which.Should().StartWith("page.md:1: the ```csharp block names no source.");
    }

    [Theory]
    [InlineData("~~~csharp\nvar x = 1;\n~~~\n", "page.md:1: a ~~~ fence")]
    [InlineData("````csharp\nvar x = 1;\n````\n", "page.md:1: a fence of four or more backticks")]
    [InlineData("> ```csharp\n> var x = 1;\n> ```\n", "page.md:1: a fence inside a blockquote")]
    [InlineData("> > ```csharp\n> > var x = 1;\n> > ```\n", "page.md:1: a fence inside a blockquote")]
    [Trait("Req", "NFR-28")]
    public void AFenceTheCheckDoesNotRead_IsReported(string markdown, string problem)
    {
        Check(markdown).Should().Contain(p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void AMarkerSeparatedFromItsBlockByABlankLine_LeavesTheBlockUnmarked_AndIsItselfReported()
    {
        var problems = Check("<!-- snippet: docs/snippets/Greeter.cs -->\n\n```csharp\nx\n```\n");

        problems.Should().HaveCount(2);
        problems.Should().Contain(p => p.StartsWith("page.md:1: the snippet marker is not followed", StringComparison.Ordinal));
        problems.Should().Contain(p => p.StartsWith("page.md:3: the ```csharp block names no source.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("src/Greeter.cs")]
    [InlineData("docs/snippets/Greeter.txt")]
    [InlineData("docs/snippets/../../src/Greeter.cs")]
    [InlineData("README.md")]
    [Trait("Req", "NFR-28")]
    public void AMarkerWhoseSourceIsNotACompiledFileOfTheDocsOrTests_IsReported(string path)
    {
        Check(Page($"<!-- snippet: {path} -->", _source.TrimEnd('\n')))
            .Should().Equal($"page.md:6: the block's source {path} is not a .cs file under docs/snippets/ or tests/, which the build compiles.");
    }

    [Theory]
    [InlineData("<!-- snippet: docs/snippets/Missing.cs -->", "the block's source docs/snippets/Missing.cs does not exist.")]
    [InlineData("<!-- snippet: docs/snippets/Greeter.cs#unknown -->", "the block's source docs/snippets/Greeter.cs#unknown cannot be read: it has no line \"#region unknown\".")]
    [InlineData("<!-- snippet: docs/snippets/Twice.cs#a -->", "the block's source docs/snippets/Twice.cs#a cannot be read: it has the line \"#region a\" 2 times; a region name must be unique in its file.")]
    [InlineData("<!-- snippet: docs/snippets/Unended.cs#a -->", "the block's source docs/snippets/Unended.cs#a cannot be read: its region \"a\" has no #endregion after it.")]
    [Trait("Req", "NFR-28")]
    public void AMarkerWhoseFileOrRegionIsNotThereExactlyOnce_IsReported(string marker, string problem)
    {
        Check(Page(marker, "x")).Should().Equal($"page.md:6: {problem}");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ARegionPrefixOfAnother_IsNotTakenForIt()
    {
        var source = "#region greeting\nwrong\n#endregion\n#region greet\nright\n#endregion\n";

        DocSnippets.Extract(source, "greet").Should().Be("right");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ASourceWithWindowsLineEndings_MatchesABlockWithUnixOnes_AndTheOtherWayRound()
    {
        Check(Page("<!-- snippet: docs/snippets/Crlf.cs#body -->", "int b;")).Should().BeEmpty();
        Check(Page("<!-- snippet: docs/snippets/Greeter.cs#greet -->", "var greeting = $\"Hello, {name}\";\n\nreturn greeting;").Replace("\n", "\r\n", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void TheDedent_IsTheSmallestIndentOfTheNonBlankLines_SoNestedLinesKeepTheirOwn()
    {
        var source = "class A\n{\n        #region r\n        if (x)\n        {\n            y();\n        }\n\n    \n        #endregion\n}\n";

        DocSnippets.Extract(source, "r").Should().Be("if (x)\n{\n    y();\n}");
    }

    [Theory]
    [InlineData("{ \"Bellhop\": { \"LeaseDuration\": \"00:01:00\" } }", true)]
    [InlineData("{ \"Bellhop\": { \"LeaseDuration\": \"00:01:00\", } }", false)]
    [InlineData("{ \"Bellhop\": ", false)]
    [Trait("Req", "NFR-28")]
    public void AJsonBlock_IsReportedOnlyWhenItDoesNotParse(string json, bool parses)
    {
        var problems = Check($"Settings:\n\n```json\n{json}\n```\n");

        if (parses)
        {
            problems.Should().BeEmpty();
        }
        else
        {
            problems.Should().ContainSingle().Which.Should().StartWith("page.md:3: the JSON block does not parse:");
        }
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void AFenceNeverClosed_IsReported()
    {
        Check("<!-- snippet: docs/snippets/Greeter.cs -->\n```csharp\nx\n").Should().Equal("page.md: The fence on line 2 is never closed.");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void Regions_ListsEveryRegionOfAFile()
    {
        DocSnippets.Regions(_source + "\n#region second\n#endregion\n").Should().Equal("greet", "second");
    }
}
