using Bellhop.Packaging.Tests.PublicApi;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.Deprecation;

/// <summary>
/// The deprecation rule refuses what it must: the reader finds every [Obsolete] an application can see on the fixtures
/// compiled into this assembly, and the rule reports exactly those that do not warn with a documented Bellhop id.
/// </summary>
public sealed class DeprecationRulesTests
{
    private const string _helpPage = "https://bellhop.dotfinity.eu/diagnostics/";

    private static readonly string _fixtures = typeof(DeprecationFixtures).FullName! + ".";

    private static readonly IReadOnlySet<string> _analyzerIds = new HashSet<string>(StringComparer.Ordinal) { "BELLHOP001", "BELLHOP002" };

    private static readonly IReadOnlySet<string> _documented = new HashSet<string>(StringComparer.Ordinal) { "BELLHOP901" };

    private static readonly Lazy<IReadOnlyList<Deprecation>> _fixtureDeprecations = new(() =>
    {
        using var assembly = File.OpenRead(typeof(DeprecationFixtures).Assembly.Location);
        return [.. DeprecationReader.Read(assembly).Where(d => d.Api.StartsWith(_fixtures, StringComparison.Ordinal))];
    });

    private static Deprecation Fixture(string member) => _fixtureDeprecations.Value.Single(d => d.Api == _fixtures + member);

    [Fact]
    [Trait("Req", "NFR-21")]
    public void TheReader_FindsEveryObsoleteAnApplicationCanSee_OnEachKindOfMember()
    {
        _fixtureDeprecations.Value.Select(d => d.Api[_fixtures.Length..]).Should().BeEquivalentTo(
            "Kept", "Plain", "ForeignId", "AnalyzersId", "NoLink", "ForeignLink", "Undocumented", "PlainType",
            "WithRequiredMemberAndPlainConstructor..ctor", "Members.ProtectedPlain");
    }

    [Fact]
    [Trait("Req", "NFR-21")]
    public void TheReader_ReadsTheAttributesArguments()
    {
        Fixture("Kept").Should().Be(new Deprecation(_fixtures + "Kept", "Use Kept.", "BELLHOP901", DeprecationFixtures.HelpLink));
        Fixture("Plain").Should().Be(new Deprecation(_fixtures + "Plain", "Use Kept.", null, null));
    }

    [Fact]
    [Trait("Req", "NFR-21")]
    public void TheRule_ReportsExactlyTheDeprecationsThatDoNotWarnWithADocumentedBellhopId()
    {
        var violations = DeprecationRules.Violations(_fixtureDeprecations.Value, _helpPage, _analyzerIds, _documented);

        violations.Select(v => v[_fixtures.Length..v.IndexOf(':', StringComparison.Ordinal)]).Should().BeEquivalentTo(
            "Plain", "ForeignId", "AnalyzersId", "NoLink", "ForeignLink", "Undocumented", "PlainType",
            "WithRequiredMemberAndPlainConstructor..ctor", "Members.ProtectedPlain");
    }

    [Theory]
    [Trait("Req", "NFR-21")]
    [InlineData("Plain", "it has no DiagnosticId, so a use warns with the compiler's general CS0618; its UrlFormat (none) is not " + _helpPage + "#{0}")]
    [InlineData("ForeignId", "its DiagnosticId CA9999 is not a Bellhop deprecation's, BELLHOP900 to BELLHOP999")]
    [InlineData("AnalyzersId", "its DiagnosticId BELLHOP001 is not a Bellhop deprecation's, BELLHOP900 to BELLHOP999; its DiagnosticId BELLHOP001 is an analyzer's")]
    [InlineData("NoLink", "its UrlFormat (none) is not " + _helpPage + "#{0}")]
    [InlineData("ForeignLink", "its UrlFormat https://example.com/diagnostics/{0} is not " + _helpPage + "#{0}")]
    [InlineData("Undocumented", "docs/diagnostics.md lists no BELLHOP902 under ## Deprecated APIs")]
    public void TheRule_NamesWhatEachDeprecationLacks(string member, string problems) =>
        DeprecationRules.Violations([Fixture(member)], _helpPage, _analyzerIds, _documented).Should().Equal(
            $"{_fixtures}{member}: [Obsolete] does not warn with a documented Bellhop id: {problems}.");

    [Fact]
    [Trait("Req", "NFR-21")]
    public void ABellhopIdAnAnalyzerAlsoUses_IsRefused()
    {
        var deprecation = new Deprecation("Bellhop.Old", "Use New.", "BELLHOP950", _helpPage + "#{0}");

        DeprecationRules.Violations([deprecation], _helpPage, new HashSet<string> { "BELLHOP950" }, new HashSet<string> { "BELLHOP950" })
            .Should().Equal("Bellhop.Old: [Obsolete] does not warn with a documented Bellhop id: its DiagnosticId BELLHOP950 is an analyzer's.");
    }

    [Theory]
    [Trait("Req", "NFR-21")]
    [InlineData(_helpPage + "#{0}", true)]
    [InlineData(_helpPage + "#deprecated-apis", true)]
    [InlineData(_helpPage, true)]
    [InlineData(_helpPage + "x#{0}", false)]
    [InlineData("https://github.com/someone-else/bellhop/blob/main/docs/diagnostics.md#{0}", false)]
    public void AHelpLink_IsTheDiagnosticsPageOrAnAnchorOnIt(string urlFormat, bool accepted) =>
        DeprecationRules.Violations([new Deprecation("Bellhop.Old", null, "BELLHOP901", urlFormat)], _helpPage, _analyzerIds, _documented)
            .Should().HaveCount(accepted ? 0 : 1);

    [Fact]
    [Trait("Req", "NFR-21")]
    public void TheDocumentedIds_AreTheFirstCellsOfTheDeprecatedApisTable_Only()
    {
        const string Page = """
            # Diagnostics

            ## Analyzers

            | Id | Severity | Reported when |
            |---|---|---|
            | `BELLHOP001` | warning | A job type has no name. |

            ## Deprecated APIs

            | Id | Deprecated in | Removed in | API | Use instead |
            |---|---|---|---|---|
            | `BELLHOP901` | 1.2.0 | 2.0.0 | `JobContext.Old` | `JobContext.New` |
            | BELLHOP902 | 1.3.0 | | `Other` | `Another` |

            ## Later

            | `BELLHOP903` | not this section's |
            """;

        DeprecationRules.DocumentedIds(Page).Should().BeEquivalentTo("BELLHOP901", "BELLHOP902");
    }

    [Fact]
    [Trait("Req", "NFR-21")]
    public void TheRepositorysIds_AreReadFromTheAnalyzerReleasesAndTheDiagnosticsPage()
    {
        var analyzerIds = DeprecationRules.AnalyzerIds(DeprecationRules.AnalyzerReleases.Select(path => File.ReadAllText(Path.Combine(Repository.Root, path))));

        analyzerIds.Should().Contain(["BELLHOP001", "BELLHOP002", "BELLHOP003", "BELLHOP004", "BELLHOP005"]);
        File.ReadAllText(Path.Combine(Repository.Root, DeprecationRules.DiagnosticsPage)).Should().Contain(DeprecationRules.DeprecatedApisHeading);
        DeprecationRules.HelpPage(File.ReadAllText(Path.Combine(Repository.Root, ReleaseBaseline.PropsPath))).Should().Be(_helpPage);
    }
}
