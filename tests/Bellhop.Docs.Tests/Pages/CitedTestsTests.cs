using System.Text.RegularExpressions;
using Bellhop.Docs.Tests.TestSupport;

namespace Bellhop.Docs.Tests.Pages;

/// <summary>
/// The concepts page names, after each section, the tests that prove it ("Proved by `Class.Method`"); every test it
/// names exists, so a renamed or deleted test cannot leave the page citing nothing.
/// </summary>
public sealed partial class CitedTestsTests
{
    private const string Page = "docs/concepts.md";

    [Fact]
    [Trait("Req", "NFR-25")]
    public void EveryTestTheConceptsPageCites_IsATestMethodOfThatClass_UnderTestsOrInTheConformanceSuite()
    {
        var citations = Citations(Repository.Read(Page));
        // A store test the suite runs on every store is declared on its suite class, under src/, and cited by that name.
        var sources = Repository.CSharpFiles("tests").Concat(Repository.CSharpFiles(Path.Combine("src", "Bellhop.Storage.Conformance")))
            .Select(Repository.Read).ToList();

        var missing = citations
            .Where(cited => !sources.Any(source => Declares(source, cited.Class, cited.Method)))
            .Select(cited => $"{cited.Class}.{cited.Method}")
            .ToList();

        citations.Should().HaveCountGreaterThan(20, "each concept names the tests that prove it");
        missing.Should().BeEmpty($"every test {Page} cites must exist under tests/ or in the conformance suite");
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    public void EverySectionOfTheConceptsPage_NamesTheTestsThatProveIt()
    {
        var sections = Repository.Read(Page).Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n## ").Skip(1).ToList();

        sections.Should().NotBeEmpty();
        sections.Where(section => Citations(section).Count == 0).Select(section => section.Split('\n')[0])
            .Should().BeEmpty("a concept the page states is proved by a test it names");
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    public void TheCitationCheck_FindsAMethodOnlyInAFileThatDeclaresItsClass()
    {
        const string source = "public sealed class RetryTests\n{\n    [Fact]\n    public void Retries_Once() { }\n}\n";

        Declares(source, "RetryTests", "Retries_Once").Should().BeTrue();
        Declares(source, "RetryTests", "Retries_Twice").Should().BeFalse();
        Declares(source, "TimeoutTests", "Retries_Once").Should().BeFalse();
        Citations("Proved by `RetryTests.Retries_Once` and `TimeoutTests.Fires`.\n\nSee `TimeMode.Local`.")
            .Should().Equal(("RetryTests", "Retries_Once"), ("TimeoutTests", "Fires"));
    }

    // Only the "Proved by" lines cite tests; the rest of the page names API members the same way.
    private static List<(string Class, string Method)> Citations(string markdown) =>
        [.. markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(line => line.StartsWith("Proved by ", StringComparison.Ordinal))
            .SelectMany(line => CitationPattern().Matches(line))
            .Select(match => (match.Groups["class"].Value, match.Groups["method"].Value))];

    private static bool Declares(string source, string className, string method) =>
        Regex.IsMatch(source, $@"\bclass\s+{Regex.Escape(className)}\b") &&
        Regex.IsMatch(source, $@"\b(?:void|Task)\s+{Regex.Escape(method)}\s*\(");

    [GeneratedRegex(@"`(?<class>[A-Z][A-Za-z0-9]*)\.(?<method>[A-Z][A-Za-z0-9_]*)`")]
    private static partial Regex CitationPattern();
}
