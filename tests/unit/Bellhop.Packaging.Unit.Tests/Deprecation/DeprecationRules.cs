using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Packaging.Tests.Deprecation;

/// <summary>
/// The rule a deprecated API must keep for its warning to count: an <see cref="ObsoleteAttribute"/> with a Bellhop
/// diagnostic id from BELLHOP900 to BELLHOP999 that no analyzer uses, never the compiler's general CS0618, a help link
/// to the diagnostics page, and a row for its id in that page's "Deprecated APIs" table. An application can then see
/// what it uses, read why, and suppress or raise exactly that deprecation by its id.
/// </summary>
public static partial class DeprecationRules
{
    public const string DiagnosticsPage = "docs/diagnostics.md";

    public const string DeprecatedApisHeading = "## Deprecated APIs";

    public static readonly IReadOnlyList<string> AnalyzerReleases =
        ["src/Bellhop.Analyzers/AnalyzerReleases.Shipped.md", "src/Bellhop.Analyzers/AnalyzerReleases.Unshipped.md"];

    /// <summary>The diagnostics page's address on the default branch, from the PackageProjectUrl of a src/Directory.Build.props text.</summary>
    public static string HelpPage(string propsText)
    {
        var url = XDocument.Parse(propsText).Descendants().SingleOrDefault(e => e.Name.LocalName == "PackageProjectUrl")?.Value.Trim()
            ?? throw new InvalidDataException($"{ReleaseBaseline.PropsPath} sets no PackageProjectUrl.");
        return $"{url.TrimEnd('/')}/blob/main/{DiagnosticsPage}";
    }

    /// <summary>
    /// Every deprecation that breaks the rule, one readable line each, naming the API and everything it lacks; empty
    /// when each one warns with a documented Bellhop id.
    /// </summary>
    /// <param name="deprecations">The deprecations, from <see cref="DeprecationReader"/>.</param>
    /// <param name="helpPage">The diagnostics page's address, from <see cref="HelpPage"/>; a help link is that page or an anchor on it.</param>
    /// <param name="analyzerIds">The ids the analyzers report, which a deprecation may not take.</param>
    /// <param name="documentedIds">The ids the diagnostics page's "Deprecated APIs" table lists.</param>
    public static IReadOnlyList<string> Violations(
        IEnumerable<Deprecation> deprecations, string helpPage, IReadOnlySet<string> analyzerIds, IReadOnlySet<string> documentedIds)
    {
        var violations = new List<string>();
        foreach (var deprecation in deprecations)
        {
            var problems = new List<string>();
            var id = deprecation.DiagnosticId;
            if (id is null)
            {
                problems.Add("it has no DiagnosticId, so a use warns with the compiler's general CS0618");
            }
            else if (!IdPattern().IsMatch(id))
            {
                problems.Add($"its DiagnosticId {id} is not a Bellhop deprecation's, BELLHOP900 to BELLHOP999");
            }

            if (id is not null && analyzerIds.Contains(id))
            {
                problems.Add($"its DiagnosticId {id} is an analyzer's");
            }

            if (deprecation.UrlFormat is not { } url || !(url == helpPage || url.StartsWith(helpPage + "#", StringComparison.Ordinal)))
            {
                problems.Add($"its UrlFormat {deprecation.UrlFormat ?? "(none)"} is not {helpPage}#{{0}}");
            }

            if (id is not null && IdPattern().IsMatch(id) && !documentedIds.Contains(id))
            {
                problems.Add($"{DiagnosticsPage} lists no {id} under {DeprecatedApisHeading}");
            }

            if (problems.Count > 0)
            {
                violations.Add($"{deprecation.Api}: [Obsolete] does not warn with a documented Bellhop id: {string.Join("; ", problems)}.");
            }
        }

        return violations;
    }

    /// <summary>The ids the analyzer release files list, the first column of their rules' tables.</summary>
    public static IReadOnlySet<string> AnalyzerIds(IEnumerable<string> releaseFiles) =>
        releaseFiles.SelectMany(text => text.ReplaceLineEndings("\n").Split('\n'))
            .Select(line => AnalyzerRowPattern().Match(line))
            .Where(match => match.Success)
            .Select(match => match.Groups["id"].Value)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The ids the diagnostics page's "Deprecated APIs" table lists, the first cell of each row, with or without a code span.</summary>
    public static IReadOnlySet<string> DocumentedIds(string diagnosticsMarkdown)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var inSection = false;
        foreach (var line in diagnosticsMarkdown.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inSection = line == DeprecatedApisHeading;
            }
            else if (inSection && DocumentedRowPattern().Match(line) is { Success: true } row)
            {
                ids.Add(row.Groups["id"].Value);
            }
        }

        return ids;
    }

    [GeneratedRegex(@"^BELLHOP9\d\d$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^(?<id>BELLHOP\d{3})\s*\|")]
    private static partial Regex AnalyzerRowPattern();

    [GeneratedRegex(@"^\|\s*`?(?<id>BELLHOP\d{3})`?\s*\|")]
    private static partial Regex DocumentedRowPattern();
}
