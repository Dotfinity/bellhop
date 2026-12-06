using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// The release check of docs/upgrading/: the repository's folder keeps the rules for this build against the release
/// baseline, and the rule itself is proved on folders in memory, so the real check cannot pass by reading nothing.
/// </summary>
public sealed class UpgradeGuidesTests
{
    private const string _readme = "# Upgrading\n\nOne page per major version.\n";

    private const string _v2 = """
        # Bellhop 2

        ## Upgrading from 1.x

        Steps.

        ## Breaking changes

        - One.

        ```markdown
        ## Breaking changes
        ```
        """;

    private static Dictionary<string, string> Pages(params (string Name, string Text)[] pages) =>
        new[] { ("README.md", _readme) }.Concat(pages).ToDictionary(page => page.Item1, page => page.Item2, StringComparer.Ordinal);

    [Fact]
    [Trait("Req", "NFR-22")]
    public void TheRepositorysUpgradeGuides_KeepTheRules_ForThisBuildAgainstTheReleaseBaseline()
    {
        var props = Repository.Read(ReleaseBaseline.PropsPath);
        var (versionPrefix, _) = ReleaseBaseline.ReadProps(props);
        var versionSuffix = ReleaseBaseline.ReadVersionSuffix(props);
        var folder = Path.Combine(Repository.Root, UpgradeGuides.Directory);
        Directory.Exists(folder).Should().BeTrue("{0} holds the upgrade guides and its README the layout", UpgradeGuides.Directory);
        var pages = Directory.GetFiles(folder, "*.md").ToDictionary(path => Path.GetFileName(path), File.ReadAllText, StringComparer.Ordinal);

        pages.Should().ContainKey(UpgradeGuides.Readme);
        UpgradeGuides.Violations(pages, versionPrefix, versionSuffix, ReleaseBaseline.Current.Version).Should().BeEmpty(
            "build {0} against the baseline {1} ({2})", versionPrefix, ReleaseBaseline.Current.Version, ReleaseBaseline.Current.Reference);
    }

    [Theory]
    [Trait("Req", "NFR-22")]
    [InlineData("the 1.0 release after the preview", "1.0.0", null, "0.1.0")]
    [InlineData("a minor release of major 2 after 2.x", "2.1.0", null, "2.0.0")]
    [InlineData("a patch release of major 2 after 2.x", "2.0.1", null, "2.0.0")]
    [InlineData("a pre-release of major 2", "2.0.0", "preview.1", "1.4.0")]
    public void ABuildThatIsNoMajorRelease_NeedsNoGuide(string what, string versionPrefix, string? versionSuffix, string baseline) =>
        UpgradeGuides.Violations(Pages(), versionPrefix, versionSuffix, baseline).Should().BeEmpty("{0} is no major release from 2 on", what);

    [Fact]
    [Trait("Req", "NFR-22")]
    public void AMajorRelease_WithItsGuideAndBreakingChangeList_IsAccepted() =>
        UpgradeGuides.Violations(Pages(("v2.md", _v2)), "2.0.0", null, "1.4.0").Should().BeEmpty();

    [Fact]
    [Trait("Req", "NFR-22")]
    public void AMajorRelease_WithoutItsPage_IsRefused()
    {
        UpgradeGuides.Violations(Pages(), "2.0.0", null, "1.4.0").Should().ContainSingle()
            .Which.Should().StartWith("docs/upgrading/v2.md is missing: this build releases major version 2 after 1.4.0");
        UpgradeGuides.Violations(Pages(("v2.md", _v2)), "3.0.0", null, "2.5.0").Should().ContainSingle()
            .Which.Should().StartWith("docs/upgrading/v3.md is missing", "the previous major's page is not this one's");
    }

    [Theory]
    [Trait("Req", "NFR-22")]
    [InlineData("no breaking-change list", "## Breaking changes\n", "## Changes\n", "docs/upgrading/v2.md has no \"## Breaking changes\" section; it holds exactly one.")]
    [InlineData("no guide", "## Upgrading from 1.x\n", "## Upgrading\n", "docs/upgrading/v2.md has no \"## Upgrading from 1.x\" section; it holds exactly one.")]
    [InlineData("the guide from another major", "## Upgrading from 1.x\n", "## Upgrading from 0.x\n", "docs/upgrading/v2.md has no \"## Upgrading from 1.x\" section")]
    [InlineData("a second breaking-change list", "- One.\n", "- One.\n\n## Breaking changes\n\n- Two.\n", "docs/upgrading/v2.md has 2 \"## Breaking changes\" sections (lines 7, 11); keep one.")]
    [InlineData("a second guide", "Steps.\n", "Steps.\n\n## Upgrading from 1.x\n", "docs/upgrading/v2.md has 2 \"## Upgrading from 1.x\" sections (lines 3, 7); keep one.")]
    public void AMajorVersionsPage_WithoutExactlyOneOfEachSection_IsRefused(string what, string old, string replacement, string expected)
    {
        var page = _v2.ReplaceLineEndings("\n");
        page.Should().Contain(old);
        var pages = Pages(("v2.md", page.Replace(old, replacement, StringComparison.Ordinal)));

        UpgradeGuides.Violations(pages, "2.0.0", null, "1.4.0").Should().ContainSingle(what).Which.Should().StartWith(expected);
        UpgradeGuides.Violations(pages, "2.1.0", null, "2.0.0").Should().ContainSingle("a page present is checked on every build, not only its major's release");
    }

    [Theory]
    [Trait("Req", "NFR-22")]
    [InlineData("v1.md")]
    [InlineData("v02.md")]
    [InlineData("guide.md")]
    public void APageThatIsNoMajorVersionsFrom2On_IsRefused(string name) =>
        UpgradeGuides.Violations(Pages((name, _v2)), "1.0.0", null, "0.1.0").Should().ContainSingle()
            .Which.Should().StartWith($"docs/upgrading/{name} is not a major version's page");

    [Fact]
    [Trait("Req", "NFR-22")]
    public void AFolderWithoutItsReadme_IsRefused() =>
        UpgradeGuides.Violations(new Dictionary<string, string>(), "1.0.0", null, "0.1.0").Should().ContainSingle()
            .Which.Should().Be("docs/upgrading/README.md is missing; it explains the folder's layout.");
}
