using System.Xml.Linq;
using Bellhop.Analyzers.Tests.TestSupport;

namespace Bellhop.Analyzers.Tests;

/// <summary>
/// Every rule links to where it is documented: its row in docs/diagnostics.md, by an anchor named by its id, on the
/// docs site, the package project URL, so the IDE's link from a warning leads to the rule.
/// </summary>
public sealed class HelpLinkTests
{
    private const string _diagnosticsPage = "docs/diagnostics.md";

    private static readonly Lazy<string> _root = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the tests run from the repository's build output.");
    });

    [Fact]
    [Trait("Req", "TECH-107")]
    [Trait("Req", "TECH-108")]
    [Trait("Req", "TECH-109")]
    [Trait("Req", "TECH-110")]
    [Trait("Req", "TECH-111")]
    public void EveryRule_LinksToItsAnchorOnTheDiagnosticsPage_WhichHasIt()
    {
        var projectUrl = XDocument.Load(Path.Combine(_root.Value, "src", "Directory.Build.props"))
            .Descendants().Single(e => e.Name.LocalName == "PackageProjectUrl").Value.Trim().TrimEnd('/');
        var page = File.ReadAllText(Path.Combine(_root.Value, _diagnosticsPage));
        var rules = AnalyzerRun.AllAnalyzers.SelectMany(a => a.SupportedDiagnostics).DistinctBy(d => d.Id).ToList();

        rules.Select(d => d.Id).Should().BeEquivalentTo(["BELLHOP001", "BELLHOP002", "BELLHOP003", "BELLHOP004", "BELLHOP005"]);
        rules.Should().AllSatisfy(rule =>
        {
            rule.HelpLinkUri.Should().Be($"{projectUrl}/diagnostics/#{rule.Id}", "the link leads to {0}'s row", rule.Id);
            page.Should().Contain($"| <a id=\"{rule.Id}\"></a>`{rule.Id}` |", "{0} documents {1} in a row with its anchor", _diagnosticsPage, rule.Id);
        });
    }
}
