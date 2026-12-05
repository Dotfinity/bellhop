using System.Globalization;
using System.Text.RegularExpressions;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// The release check of CHANGELOG.md, in the Keep a Changelog 1.1.0 style: one level-2 heading per version, newest
/// first, each with level-3 headings that group its changes.
/// </summary>
/// <remarks>
/// <para>A version heading is one of:</para>
/// <list type="bullet">
/// <item><c>## [Unreleased]</c>, at most once and before every version;</item>
/// <item><c>## [X.Y.Z] - YYYY-MM-DD</c>, a released version and its date;</item>
/// <item><c>## [X.Y.Z] - Unreleased</c>, the version being prepared.</item>
/// </list>
/// <para>
/// Each version is listed at most once, in descending order, and every entry has at least one group: Added, Changed,
/// Deprecated, Removed, Fixed, Security or Known limitations. A release build needs a dated entry for its
/// VersionPrefix; a pre-release build needs an entry for its VersionPrefix, or one marked Unreleased for a later
/// version, which it prepares: a later version already released and dated does not stand for it. Fenced code blocks are
/// not read.
/// </para>
/// <para>
/// A release is the commit whose src/Directory.Build.props sets no VersionSuffix. The check reads the committed props,
/// so a release packed from a pre-release commit with -p:VersionSuffix= on the command line is not seen as one.
/// </para>
/// </remarks>
internal static partial class Changelog
{
    public const string Path = "CHANGELOG.md";

    public static readonly IReadOnlyList<string> Groups = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security", "Known limitations"];

    /// <summary>Every way the changelog breaks the rules for this build, one readable line each; empty when it keeps them.</summary>
    /// <param name="markdown">The changelog's text.</param>
    /// <param name="versionPrefix">The build's VersionPrefix, such as 1.0.0.</param>
    /// <param name="versionSuffix">The build's VersionSuffix, such as preview.1, or null for a release build.</param>
    public static IReadOnlyList<string> Violations(string markdown, string versionPrefix, string? versionSuffix)
    {
        var violations = new List<string>();
        var entries = Read(markdown, violations);
        var seen = new Dictionary<Version, int>();
        Entry? previous = null;
        foreach (var entry in entries)
        {
            if (entry.Version is null)
            {
                if (previous is not null)
                {
                    violations.Add($"{Path}:{entry.Line}: [Unreleased] comes after [{previous.Label}]; it is listed at most once, as the first entry.");
                }
            }
            else if (!seen.TryAdd(entry.Version, entry.Line))
            {
                violations.Add($"{Path}:{entry.Line}: a second entry for {entry.Label} (the first is on line {seen[entry.Version]}); keep one.");
            }
            else if (previous?.Version is not null && entry.Version > previous.Version)
            {
                violations.Add($"{Path}:{entry.Line}: {entry.Label} comes after {previous.Label}; list the versions newest first.");
            }

            if (entry.Groups == 0)
            {
                violations.Add($"{Path}:{entry.Line}: the entry for [{entry.Label}] has no group of changes; add a level-3 heading such as ### Added.");
            }

            previous = entry;
        }

        violations.AddRange(BuildViolations(entries, versionPrefix, versionSuffix));
        return violations;
    }

    private static IEnumerable<string> BuildViolations(List<Entry> entries, string versionPrefix, string? versionSuffix)
    {
        if (!System.Version.TryParse(versionPrefix, out var build) || build.Build < 0 || build.Revision >= 0)
        {
            yield return $"the build's VersionPrefix {versionPrefix} is not a version X.Y.Z.";
            yield break;
        }

        if (versionSuffix is null)
        {
            var own = entries.Where(e => e.Version == build).ToList();
            if (own.Count == 0)
            {
                yield return $"{Path} has no entry for {versionPrefix}, which this build releases; add ## [{versionPrefix}] - <its date> with its changes.";
            }
            else if (own.FirstOrDefault(e => e.MarkedUnreleased) is { } undated)
            {
                yield return $"{Path}:{undated.Line}: the entry for {versionPrefix} has no date, but this build releases it; replace Unreleased with the release date, YYYY-MM-DD.";
            }
        }
        else if (!entries.Any(e => e.Version == build || (e.Version > build && e.MarkedUnreleased)))
        {
            yield return $"{Path} has no entry for {versionPrefix} or a later version marked Unreleased, which this pre-release ({versionPrefix}-{versionSuffix}) prepares; add ## [{versionPrefix}] - Unreleased.";
        }
    }

    private static List<Entry> Read(string markdown, List<string> violations)
    {
        var entries = new List<Entry>();
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var fenced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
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
                if (ParseHeading(i + 1, line, violations) is { } entry)
                {
                    entries.Add(entry);
                }
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                var group = line[4..].Trim();
                if (entries.Count == 0)
                {
                    violations.Add($"{Path}:{i + 1}: the group \"{group}\" is above every version's entry; move it under one.");
                }
                else if (!Groups.Contains(group, StringComparer.Ordinal))
                {
                    violations.Add($"{Path}:{i + 1}: \"{group}\" is not a group of changes; use one of {string.Join(", ", Groups)}.");
                }
                else
                {
                    entries[^1].Groups++;
                }
            }
        }

        return entries;
    }

    private static Entry? ParseHeading(int line, string heading, List<string> violations)
    {
        if (heading == "## [Unreleased]")
        {
            return new Entry(line, null, markedUnreleased: true);
        }

        var match = VersionHeadingPattern().Match(heading);
        if (!match.Success)
        {
            violations.Add(
                $"{Path}:{line}: \"{heading}\" is not a version's heading; write ## [Unreleased], ## [X.Y.Z] - YYYY-MM-DD or ## [X.Y.Z] - Unreleased.");
            return null;
        }

        var version = System.Version.Parse(match.Groups["version"].Value);
        var when = match.Groups["when"].Value;
        if (when != "Unreleased" && !DateOnly.TryParseExact(when, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            // Kept as an entry, so its groups are not counted as the previous entry's.
            violations.Add($"{Path}:{line}: the date of {version.ToString(3)}, {when}, is no date; write it as YYYY-MM-DD.");
        }

        return new Entry(line, version, markedUnreleased: when == "Unreleased");
    }

    // SemVer's version core: no leading zeros, no pre-release or build part.
    [GeneratedRegex(@"^## \[(?<version>(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*))\] - (?<when>Unreleased|\d{4}-\d{2}-\d{2})$")]
    private static partial Regex VersionHeadingPattern();

    private sealed class Entry(int line, Version? version, bool markedUnreleased)
    {
        public int Line { get; } = line;

        /// <summary>Null for [Unreleased].</summary>
        public Version? Version { get; } = version;

        /// <summary>Whether the entry has no date: [Unreleased], or a version marked Unreleased.</summary>
        public bool MarkedUnreleased { get; } = markedUnreleased;

        public int Groups { get; set; }

        public string Label => Version?.ToString(3) ?? "Unreleased";
    }
}
