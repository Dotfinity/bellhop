using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Bellhop.Packaging.Tests.PublicApi;

/// <summary>
/// The ways package validation, the release gate's API comparison, could be silenced without a change to its own
/// settings: a suppression file, which ApiCompat reads from CompatibilitySuppressions.xml beside a project or from any
/// file an ApiCompatSuppressionFile names, and a CPnnnn id in NoWarn or WarningsNotAsErrors, which hides a breaking
/// change or lets it pass as a warning.
/// </summary>
public static partial class PackageValidationSilencing
{
    public const string SuppressionFileName = "CompatibilitySuppressions.xml";

    /// <summary>
    /// Every way the files silence package validation, one readable line each, naming the file; empty when none does.
    /// </summary>
    /// <param name="msbuildFiles">The MSBuild files the packages are built with, each path relative to the root and its text.</param>
    /// <param name="srcFiles">Every file under src/, relative to the root with forward slashes.</param>
    public static IReadOnlyList<string> Violations(IReadOnlyDictionary<string, string> msbuildFiles, IEnumerable<string> srcFiles)
    {
        var violations = new List<string>();
        violations.AddRange(srcFiles
            .Where(path => Path.GetFileName(path).Equals(SuppressionFileName, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .Select(path => $"{path} suppresses differences package validation found; fix the break, or make it in a major version."));

        foreach (var (path, text) in msbuildFiles.OrderBy(file => file.Key, StringComparer.Ordinal))
        {
            foreach (var element in XDocument.Parse(text).Descendants())
            {
                var name = element.Name.LocalName;
                if (name == "ApiCompatSuppressionFile")
                {
                    var file = element.Attribute("Include")?.Value ?? element.Value.Trim();
                    violations.Add($"{path} names the suppression file {file} with ApiCompatSuppressionFile; package validation must report every difference.");
                }
                else if (name is "NoWarn" or "WarningsNotAsErrors"
                    && CompatibilityIdPattern().Matches(element.Value).Select(match => match.Value).Distinct().ToList() is { Count: > 0 } ids)
                {
                    violations.Add($"{path} puts {string.Join(", ", ids)} in {name}, which silences package validation; remove it.");
                }
            }
        }

        return violations;
    }

    [GeneratedRegex(@"\bCP\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex CompatibilityIdPattern();
}
