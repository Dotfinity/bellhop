using System.IO.Compression;
using Bellhop.Packaging.Tests.PublicApi;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.Deprecation;

/// <summary>
/// Every deprecated API of the packed first-party packages warns with a documented Bellhop diagnostic id, so a project
/// that uses it is told by id, with a link, at least one minor release before a major release removes it.
/// </summary>
public sealed class DeprecationWarningTests(PackedPackages packed) : IClassFixture<PackedPackages>
{
    [Fact]
    [Trait("Req", "NFR-21")]
    public void EveryDeprecatedApiOfThePackages_WarnsWithADocumentedBellhopId()
    {
        var root = Repository.Root;
        var helpPage = DeprecationRules.HelpPage(File.ReadAllText(Path.Combine(root, ReleaseBaseline.PropsPath)));
        var analyzerIds = DeprecationRules.AnalyzerIds(DeprecationRules.AnalyzerReleases.Select(path => File.ReadAllText(Path.Combine(root, path))));
        var documentedIds = DeprecationRules.DocumentedIds(File.ReadAllText(Path.Combine(root, DeprecationRules.DiagnosticsPage)));
        var assemblies = new List<string>();
        var deprecations = new List<Deprecation>();
        foreach (var (path, package) in packed.Packages)
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var entry in package.AssemblyEntries.Where(e => e.StartsWith("lib/", StringComparison.Ordinal) && e.EndsWith(".dll", StringComparison.Ordinal)))
            {
                using var assembly = zip.GetEntry(entry)!.Open();
                deprecations.AddRange(DeprecationReader.Read(assembly));
                assemblies.Add($"{package.Id}: {entry}");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{deprecations.Count} deprecated APIs in {assemblies.Count} assemblies:\n{string.Join('\n', assemblies)}");
        assemblies.Should().Contain("Bellhop: lib/net10.0/Bellhop.dll", "the check reads the packages' assemblies");
        packed.Packages.Values.Should().OnlyContain(
            package => assemblies.Any(a => a.StartsWith(package.Id + ": ", StringComparison.Ordinal)), "every package's assemblies are read");
        DeprecationRules.Violations(deprecations, helpPage, analyzerIds, documentedIds).Should().BeEmpty(
            "each of the {0} deprecated APIs in {1} assemblies must warn with a documented Bellhop id", deprecations.Count, assemblies.Count);
    }
}
