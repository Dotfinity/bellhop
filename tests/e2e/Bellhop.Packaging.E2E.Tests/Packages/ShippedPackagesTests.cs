using System.IO.Compression;
using Bellhop.Packaging.Tests.PublicApi;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.Packages;

public sealed class ShippedPackagesTests(PackedPackages packed) : IClassFixture<PackedPackages>
{
    private IReadOnlyCollection<PackageInfo> Packages => packed.Packages.Values.ToList();

    [Fact]
    [Trait("Req", "TECH-1")]
    [Trait("Req", "TECH-124")]
    public void EveryProjectUnderSrc_IsPacked()
    {
        var expected = Repository.PackableProjects.Select(Path.GetFileNameWithoutExtension);

        Packages.Select(p => p.Id).Should().BeEquivalentTo(expected);
    }

    [Fact]
    [Trait("Req", "TECH-50")]
    public void EveryFirstPartyDependency_IsPinnedToTheExactVersion() =>
        PackageRules.VersionViolations(Packages).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-124")]
    public void EveryPublicType_IsUnderTheBellhopNamespace()
    {
        var violations = new List<string>();
        foreach (var (path, package) in packed.Packages)
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var entry in package.AssemblyEntries.Where(PackageRules.IsFirstPartyAssembly))
            {
                using var stream = zip.GetEntry(entry)!.Open();
                violations.AddRange(PackageRules.NamespaceViolations(package.Id, PublicTypeReader.Read(stream)));
            }
        }

        violations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-8")]
    [Trait("Req", "TECH-51")]
    public void NoPackage_BundlesAThirdPartyAssembly() =>
        Packages.SelectMany(PackageRules.BundledAssemblyViolations).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-49")]
    public void EntityFrameworkCorePackage_DependsOnEfCoreRelational() =>
        Packages.Should().ContainSingle(p => p.Id == "Bellhop.EntityFrameworkCore").Subject
            .Dependencies.Select(d => d.Id).Should().Contain("Microsoft.EntityFrameworkCore.Relational");

    [Theory]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "TECH-105")]
    [InlineData("Bellhop.Testing")]
    [InlineData("Bellhop.Storage.Conformance")]
    public void PackageThatReferencesTheCoreWithoutExclusions_DependsOnItInEveryTargetsGroup(string id) =>
        Packages.Should().ContainSingle(p => p.Id == id).Subject
            .Dependencies.GroupBy(d => d.TargetFramework).Should().OnlyContain(group => group.Count(d => d.Id == "Bellhop") == 1);

    [Fact]
    [Trait("Req", "NFR-37")]
    public void DashboardPackage_ShipsTheThirdPartyNotices_AsTheRepositoryHasThem()
    {
        const string notices = "THIRD-PARTY-NOTICES.txt";
        var path = packed.Packages.Should().ContainSingle(p => p.Value.Id == "Bellhop.Dashboard").Subject.Key;

        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(notices);
        entry.Should().NotBeNull("the package embeds a front end that bundles third-party code, whose licences must travel with it");
        using var reader = new StreamReader(entry!.Open());
        reader.ReadToEnd().ReplaceLineEndings("\n").Should().Be(
            File.ReadAllText(Path.Combine(Repository.Root, notices)).ReplaceLineEndings("\n"),
            "the package ships the repository's {0}", notices);
    }
}
