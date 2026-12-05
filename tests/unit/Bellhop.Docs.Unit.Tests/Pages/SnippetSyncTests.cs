using Bellhop.Docs.Tests.TestSupport;

namespace Bellhop.Docs.Tests.Pages;

/// <summary>
/// Every page's code blocks against the compiled files they are copied from: a block that differs from its source, a
/// C# block with no source, a source or region that does not exist and a JSON block that does not parse each fail,
/// naming the page and line.
/// </summary>
public sealed class SnippetSyncTests
{
    public static TheoryData<string> Pages => [.. Repository.Pages];

    [Theory]
    [MemberData(nameof(Pages))]
    [Trait("Req", "NFR-28")]
    public void EveryBlockOnThePage_EqualsItsSource_AndEveryCSharpBlockNamesOne(string page)
    {
        var problems = DocSnippets.Check(page, Repository.Read(page), Repository.ReadOrNull);

        problems.Should().BeEmpty("every C# block is copied from a compiled file, and the copy is exact");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ThePagesChecked_IncludeTheReadmes_AndEveryDocsPage()
    {
        var docs = Directory.GetFiles(Path.Combine(Repository.Root, "docs"), "*.md", SearchOption.AllDirectories)
            .Select(path => "docs/" + Path.GetRelativePath(Path.Combine(Repository.Root, "docs"), path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => !path.Split('/').Any(part => part is "bin" or "obj"));

        Repository.Pages.Should().Contain(["README.md", "src/PACKAGE.md", "CONTRIBUTING.md", .. docs]);
        Repository.Pages.Should().NotContain(page => page.StartsWith("stories/", StringComparison.Ordinal) || page.StartsWith("specs/", StringComparison.Ordinal) || page == "research.md");
        Repository.Pages.Select(Repository.Read).SelectMany(DocSnippets.ReadBlocks).Count(block => block.Marker is not null)
            .Should().BeGreaterThan(20, "the pages show their code from snippets, so a reader that found none is broken");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void EveryRegionInTheSnippetProjectsAndTheDocsTests_IsShownOnAPage()
    {
        var shown = Repository.Pages
            .SelectMany(page => DocSnippets.ReadBlocks(Repository.Read(page)))
            .Select(block => block.Marker)
            .OfType<DocSnippets.Marker>()
            .Where(marker => marker.Region is not null)
            .Select(marker => $"{marker.Path}#{marker.Region}")
            .ToHashSet(StringComparer.Ordinal);

        var regions = Repository.CSharpFiles("docs/snippets").Concat(Repository.CSharpFiles("tests/integration/Bellhop.Docs.Integration.Tests"))
            .SelectMany(file => DocSnippets.Regions(Repository.Read(file)).Select(region => $"{file}#{region}"))
            .ToList();

        regions.Should().NotBeEmpty();
        regions.Where(region => !shown.Contains(region)).Should().BeEmpty("a region no page shows is code the docs no longer explain");
    }
}
