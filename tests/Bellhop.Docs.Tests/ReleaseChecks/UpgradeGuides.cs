using System.Globalization;
using System.Text.RegularExpressions;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// The release check of docs/upgrading/: README.md, which explains the layout, and one page per major version from 2 on,
/// vN.md, holding exactly one <c>## Upgrading from N-1.x</c> section, the guide, and exactly one
/// <c>## Breaking changes</c> section, the list. A release build of a major version M of 2 or more whose major is above
/// the release baseline's, a major release, must have vM.md; the 1.0 release needs none, as the promises start at 1.0.0.
/// Fenced code blocks are not read.
/// </summary>
internal static partial class UpgradeGuides
{
    public const string Directory = "docs/upgrading";

    public const string Readme = "README.md";

    public const string BreakingChanges = "## Breaking changes";

    /// <summary>Every way the folder breaks the rules for this build, one readable line each; empty when it keeps them.</summary>
    /// <param name="pages">The folder's Markdown files: each file's name, such as v2.md, and its text.</param>
    /// <param name="versionPrefix">The build's VersionPrefix, such as 2.0.0.</param>
    /// <param name="versionSuffix">The build's VersionSuffix, or null for a release build.</param>
    /// <param name="baselineVersion">The release baseline's VersionPrefix, the last release this build is compared with.</param>
    public static IReadOnlyList<string> Violations(
        IReadOnlyDictionary<string, string> pages, string versionPrefix, string? versionSuffix, string baselineVersion)
    {
        var violations = new List<string>();
        if (!pages.ContainsKey(Readme))
        {
            violations.Add($"{Directory}/{Readme} is missing; it explains the folder's layout.");
        }

        foreach (var (name, text) in pages.Where(page => page.Key != Readme).OrderBy(page => page.Key, StringComparer.Ordinal))
        {
            var match = GuidePattern().Match(name);
            if (!match.Success)
            {
                violations.Add($"{Directory}/{name} is not a major version's page; name it vN.md, N from 2 on, or move it out of {Directory}.");
                continue;
            }

            var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
            violations.AddRange(SectionViolations($"{Directory}/{name}", text, major));
        }

        var build = ReleaseBaseline.Major(versionPrefix);
        if (versionSuffix is null && build >= 2 && build > ReleaseBaseline.Major(baselineVersion) && !pages.ContainsKey($"v{build}.md"))
        {
            violations.Add(
                $"{Directory}/v{build}.md is missing: this build releases major version {build} after {baselineVersion}, so it needs the " +
                $"upgrade guide (## Upgrading from {build - 1}.x) and the breaking-change list ({BreakingChanges}) there.");
        }

        return violations;
    }

    private static IEnumerable<string> SectionViolations(string path, string markdown, int major)
    {
        var headings = Level2Headings(markdown);
        var guide = $"## Upgrading from {major - 1}.x";
        foreach (var section in new[] { guide, BreakingChanges })
        {
            var lines = headings.Where(heading => heading.Text == section).Select(heading => heading.Line).ToList();
            if (lines.Count == 0)
            {
                yield return $"{path} has no \"{section}\" section; it holds exactly one.";
            }
            else if (lines.Count > 1)
            {
                yield return $"{path} has {lines.Count} \"{section}\" sections (lines {string.Join(", ", lines)}); keep one.";
            }
        }
    }

    private static List<(int Line, string Text)> Level2Headings(string markdown)
    {
        var headings = new List<(int, string)>();
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var fenced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
            }
            else if (!fenced && line.StartsWith("## ", StringComparison.Ordinal))
            {
                headings.Add((i + 1, line));
            }
        }

        return headings;
    }

    // v2.md and up; v1.md and leading zeros are not major versions' pages.
    [GeneratedRegex(@"^v(?<major>[2-9]|[1-9]\d+)\.md$")]
    private static partial Regex GuidePattern();
}
