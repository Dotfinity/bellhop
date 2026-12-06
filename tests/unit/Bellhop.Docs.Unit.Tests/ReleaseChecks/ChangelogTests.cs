using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// The release check of CHANGELOG.md: the repository's changelog keeps the rules for this build's version, and the rule
/// itself is proved on changelogs in memory, so the real check cannot pass by reading nothing.
/// </summary>
public sealed class ChangelogTests
{
    // Its line numbers are the ones the tests name.
    private static readonly string _released = """
        # Changelog

        All notable changes to Bellhop.

        ## [Unreleased]

        ### Fixed

        - A fix not yet released.

        ## [1.1.0] - 2027-03-01

        ### Added

        - A feature.

        ## [1.0.0] - 2026-12-15

        ### Added

        - Everything.

        ### Known limitations

        - Some.

        ```markdown
        ## not a heading
        ```

        [1.1.0]: https://github.com/Dotfinity/bellhop/releases/tag/v1.1.0
        """.ReplaceLineEndings("\n");

    private static string Replacing(string old, string replacement)
    {
        _released.Should().Contain(old);
        return _released.Replace(old, replacement, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "NFR-23")]
    public void TheRepositorysChangelog_HasTheEntryThisBuildNeeds_AndKeepsTheFormat()
    {
        var props = Repository.Read(ReleaseBaseline.PropsPath);
        var (versionPrefix, _) = ReleaseBaseline.ReadProps(props);
        var versionSuffix = ReleaseBaseline.ReadVersionSuffix(props);
        var changelog = Repository.ReadOrNull(Changelog.Path);

        changelog.Should().NotBeNull("every release has an entry in {0} at the repository's root", Changelog.Path);
        Changelog.Violations(changelog!, versionPrefix, versionSuffix).Should().BeEmpty(
            "the changelog must have the entry build {0}{1} needs and keep its format", versionPrefix, versionSuffix is null ? string.Empty : "-" + versionSuffix);
    }

    [Theory]
    [Trait("Req", "NFR-23")]
    [InlineData("1.0.0", null)]
    [InlineData("1.1.0", null)]
    [InlineData("1.1.0", "preview.1")]
    [InlineData("1.0.0", "rc.1")]
    public void AChangelogWithTheBuildsEntry_IsAccepted(string versionPrefix, string? versionSuffix) =>
        Changelog.Violations(_released, versionPrefix, versionSuffix).Should().BeEmpty();

    [Theory]
    [Trait("Req", "NFR-23")]
    [InlineData("1.2.0", null, "has no entry for 1.2.0, which this build releases")]
    [InlineData("0.9.0", null, "has no entry for 0.9.0, which this build releases")]
    [InlineData("1.2.0", "preview.1", "has no entry for 1.2.0 or a later version marked Unreleased, which this pre-release (1.2.0-preview.1) prepares")]
    [InlineData("1.0.1", "preview.1", "has no entry for 1.0.1 or a later version marked Unreleased")]
    public void ABuildWithoutItsEntry_IsRefused(string versionPrefix, string? versionSuffix, string expected) =>
        Changelog.Violations(_released, versionPrefix, versionSuffix).Should().ContainSingle().Which.Should().Contain(expected);

    [Fact]
    [Trait("Req", "NFR-23")]
    public void AReleaseBuild_WhoseEntryIsUndated_IsRefused()
    {
        var changelog = Replacing("## [1.1.0] - 2027-03-01", "## [1.1.0] - Unreleased");

        Changelog.Violations(changelog, "1.1.0", null).Should().ContainSingle()
            .Which.Should().Be("CHANGELOG.md:11: the entry for 1.1.0 has no date, but this build releases it; replace Unreleased with the release date, YYYY-MM-DD.");
        Changelog.Violations(changelog, "1.1.0", "preview.2").Should().BeEmpty("a pre-release prepares the undated entry");
        Changelog.Violations(changelog, "1.0.0", null).Should().BeEmpty("the release of 1.0.0 has its dated entry");
    }

    [Fact]
    [Trait("Req", "NFR-23")]
    public void APreReleaseOfALaterVersionThanTheChangelogPrepares_IsRefused_ButOneOfAnEarlierIsNot()
    {
        // Today's case: the 0.x preview builds while the changelog prepares 1.0.0.
        var changelog = "## [1.0.0] - Unreleased\n\n### Added\n\n- Everything.\n";

        Changelog.Violations(changelog, "0.1.0", "preview.1").Should().BeEmpty();
        Changelog.Violations(changelog, "1.0.0", "rc.1").Should().BeEmpty();
        Changelog.Violations(changelog, "1.0.1", "preview.1").Should().ContainSingle().Which.Should().Contain("no entry for 1.0.1 or a later version marked Unreleased");
    }

    [Theory]
    [Trait("Req", "NFR-23")]
    [InlineData("a second entry for a version", "## [1.0.0] - 2026-12-15", "## [1.1.0] - 2026-12-15",
        "CHANGELOG.md:17: a second entry for 1.1.0 (the first is on line 11); keep one.")]
    [InlineData("versions out of order", "## [1.0.0] - 2026-12-15", "## [1.2.0] - 2026-12-15",
        "CHANGELOG.md:17: 1.2.0 comes after 1.1.0; list the versions newest first.")]
    [InlineData("[Unreleased] after a version", "## [1.0.0] - 2026-12-15", "## [Unreleased]",
        "CHANGELOG.md:17: [Unreleased] comes after [1.1.0]; it is listed at most once, as the first entry.")]
    [InlineData("a heading that is no version's", "## [1.0.0] - 2026-12-15", "## 1.0.0 (2026-12-15)",
        "CHANGELOG.md:17: \"## 1.0.0 (2026-12-15)\" is not a version's heading")]
    [InlineData("a pre-release version", "## [1.0.0] - 2026-12-15", "## [1.0.0-rc.1] - 2026-12-15",
        "is not a version's heading")]
    [InlineData("a version with a leading zero", "## [1.0.0] - 2026-12-15", "## [1.00.0] - 2026-12-15",
        "is not a version's heading")]
    [InlineData("a date that is no date", "## [1.0.0] - 2026-12-15", "## [1.0.0] - 2026-02-30",
        "CHANGELOG.md:17: the date of 1.0.0, 2026-02-30, is no date; write it as YYYY-MM-DD.")]
    [InlineData("a date in another format", "## [1.0.0] - 2026-12-15", "## [1.0.0] - 15.12.2026",
        "is not a version's heading")]
    [InlineData("a group that is not one of the changelog's", "### Known limitations", "### Limitations",
        "CHANGELOG.md:23: \"Limitations\" is not a group of changes; use one of Added, Changed, Deprecated, Removed, Fixed, Security, Known limitations.")]
    [InlineData("an entry without a group", "### Added\n\n- A feature.\n", "- A feature.\n",
        "CHANGELOG.md:11: the entry for [1.1.0] has no group of changes; add a level-3 heading such as ### Added.")]
    public void AChangelogBreakingTheFormat_IsRefused_ByLine(string what, string old, string replacement, string expected) =>
        Changelog.Violations(Replacing(old, replacement), "1.1.0", "preview.1").Should().ContainSingle(what).Which.Should().Contain(expected);

    [Fact]
    [Trait("Req", "NFR-23")]
    public void ASecondEntry_FurtherDown_IsRefused_AsADuplicate()
    {
        var changelog = _released + "\n## [1.1.0] - 2027-03-01\n\n### Fixed\n\n- Again.\n";

        Changelog.Violations(changelog, "1.1.0", null).Should().ContainSingle()
            .Which.Should().StartWith("CHANGELOG.md:32: a second entry for 1.1.0 (the first is on line 11)");
    }

    [Fact]
    [Trait("Req", "NFR-23")]
    public void AGroupAboveEveryEntry_IsRefused()
    {
        var changelog = Replacing("All notable changes to Bellhop.", "### Added");

        Changelog.Violations(changelog, "1.1.0", null).Should().ContainSingle()
            .Which.Should().StartWith("CHANGELOG.md:3: the group \"Added\" is above every version's entry");
    }

    [Fact]
    [Trait("Req", "NFR-23")]
    public void AnEmptyChangelog_IsRefused_ForEveryBuild()
    {
        Changelog.Violations("# Changelog\n", "1.0.0", null).Should().ContainSingle().Which.Should().Contain("has no entry for 1.0.0");
        Changelog.Violations("# Changelog\n", "0.1.0", "preview.1").Should().ContainSingle().Which.Should().Contain("has no entry for 0.1.0 or a later version");
    }
}
