using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Packaging.Tests.Packages;

public sealed class PackageRulesTests
{
    [Fact]
    [Trait("Req", "TECH-1")]
    [Trait("Req", "TECH-2")]
    [Trait("Req", "TECH-50")]
    [Trait("Req", "TECH-124")]
    [Trait("Req", "NFR-37")]
    public void ConformingPackage_PassesEveryRule()
    {
        var core = Nuspec.Package();
        var store = Nuspec.Package(id: "Bellhop.PostgreSql", groups:
        [
            ("net10.0", [("Bellhop", "[0.1.0-preview.1]")]),
        ]);

        PackageRules.MissingFrameworks(store).Should().BeEmpty();
        PackageRules.UnsupportedFrameworks(store).Should().BeEmpty();
        PackageRules.NetFrameworkTargets(store).Should().BeEmpty();
        PackageRules.VersionViolations([core, store]).Should().BeEmpty();
        PackageRules.PackageIdViolations(store).Should().BeEmpty();
        PackageRules.LicenseViolations(store).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-1")]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    [InlineData("net11.0")]
    [InlineData("netstandard2.0")]
    public void PackageWithoutNet10_Fails(string only)
    {
        var package = Nuspec.Package(libFrameworks: [only]);

        PackageRules.MissingFrameworks(package).Should().Contain(m => m.Contains("does not target net10.0"));
    }

    [Theory]
    [Trait("Req", "TECH-1")]
    [InlineData("net10.0")]
    [InlineData("netstandard2.1")]
    public void PackageWithoutNet11_Fails(string only)
    {
        var package = Nuspec.Package(libFrameworks: [only]);

        PackageRules.MissingFrameworks(package).Should().Contain(m => m.Contains("does not target net11.0"));
    }

    [Theory]
    [Trait("Req", "TECH-1")]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    [InlineData("netstandard2.0")]
    public void PackageAlsoTargetingAnUnsupportedFramework_Fails(string extra)
    {
        var package = Nuspec.Package(libFrameworks: ["net10.0", "net11.0", extra]);

        PackageRules.UnsupportedFrameworks(package).Should().ContainSingle().Which.Should().Contain(extra);
    }

    [Fact]
    [Trait("Req", "TECH-1")]
    public void ToolPackage_IsReadFromItsToolsFolder()
    {
        var package = PackageInfo.Parse(
            """<package><metadata><id>Bellhop.Cli</id><version>1.0.0</version></metadata></package>""",
            ["tools/net10.0/any/Bellhop.Cli.dll", "tools/net11.0/any/Bellhop.Cli.dll"]);

        PackageRules.MissingFrameworks(package).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-1")]
    public void FrameworkDeclaredOnlyInADependencyGroup_Counts()
    {
        var package = PackageInfo.Parse(
            """<package><metadata><id>Bellhop</id><version>1.0.0</version><dependencies><group targetFramework=".NETCoreApp10.0" /><group targetFramework=".NETCoreApp11.0" /></dependencies></metadata></package>""",
            ["content/readme.txt"]);

        PackageRules.MissingFrameworks(package).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-2")]
    [InlineData("net48")]
    [InlineData("net472")]
    [InlineData(".NETFramework4.8")]
    public void PackageTargetingNetFramework_Fails(string framework)
    {
        var package = Nuspec.Package(groups: [("net10.0", []), (framework, [])]);

        PackageRules.NetFrameworkTargets(package).Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "TECH-2")]
    [InlineData("build/net472/Bellhop.targets")]
    [InlineData("ref/net48/Bellhop.dll")]
    [InlineData("runtimes/win-x64/lib/net48/Bellhop.dll")]
    public void NetFrameworkAssetOutsideLib_Fails(string entry)
    {
        var package = PackageInfo.Parse(
            """<package><metadata><id>Bellhop</id><version>1.0.0</version></metadata></package>""",
            ["lib/net10.0/Bellhop.dll", entry]);

        PackageRules.NetFrameworkTargets(package).Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "TECH-2")]
    [InlineData(".NETFramework,Version=v4.8", "net48")]
    [InlineData(".NETCoreApp,Version=v8.0", "net8.0")]
    [InlineData(".NETCoreApp10.0", "net10.0")]
    [InlineData(".NETStandard2.0", "netstandard2.0")]
    public void NormalizeFramework_ReadsLongForms(string framework, string expected) =>
        PackageInfo.NormalizeFramework(framework).Should().Be(expected);

    [Fact]
    [Trait("Req", "TECH-1")]
    public void AnalyzerAssemblies_AreNotPackageTargets()
    {
        var package = PackageInfo.Parse(
            """<package><metadata><id>Bellhop</id><version>1.0.0</version></metadata></package>""",
            ["lib/net10.0/Bellhop.dll", "lib/net11.0/Bellhop.dll", "analyzers/dotnet/cs/Bellhop.Analyzers.dll"]);

        PackageRules.MissingFrameworks(package).Should().BeEmpty();
        PackageRules.UnsupportedFrameworks(package).Should().BeEmpty();
        PackageRules.NetFrameworkTargets(package).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-8")]
    [Trait("Req", "TECH-51")]
    [InlineData("runtimes/any/lib/net10.0/Npgsql.dll")]
    [InlineData("lib/net10.0/DistributedLock.Core.dll")]
    [InlineData("analyzers/dotnet/cs/Acme.Analyzers.dll")]
    public void ThirdPartyAssemblyBundledIntoAPackage_Fails(string entry)
    {
        var package = PackageInfo.Parse(
            """<package><metadata><id>Bellhop</id><version>1.0.0</version></metadata></package>""",
            ["lib/net10.0/Bellhop.dll", "lib/net10.0/de/Bellhop.resources.dll", entry]);

        PackageRules.BundledAssemblyViolations(package).Should().ContainSingle().Which.Should().Contain(entry);
    }

    [Fact]
    [Trait("Req", "TECH-8")]
    public void DotnetToolBundlingItsDependencies_IsAllowed()
    {
        var package = PackageInfo.Parse(
            """<package><metadata><id>Bellhop.Cli</id><version>1.0.0</version></metadata></package>""",
            ["tools/net10.0/any/Bellhop.Cli.dll", "tools/net10.0/any/System.CommandLine.dll"]);

        PackageRules.BundledAssemblyViolations(package).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-2")]
    [InlineData("net8.0", false)]
    [InlineData("net10.0", false)]
    [InlineData("net11.0", false)]
    [InlineData("netstandard2.0", false)]
    [InlineData("net48", true)]
    [InlineData("net35", true)]
    public void IsNetFramework_TellsShortMonikersApart(string framework, bool expected) =>
        PackageRules.IsNetFramework(framework).Should().Be(expected);

    [Fact]
    [Trait("Req", "TECH-50")]
    public void PackagesWithDifferentVersions_Fail()
    {
        var core = Nuspec.Package(version: "0.1.0");
        var store = Nuspec.Package(id: "Bellhop.PostgreSql", version: "0.2.0");

        PackageRules.VersionViolations([core, store]).Should().ContainSingle().Which.Should().Contain("different versions");
    }

    [Theory]
    [Trait("Req", "TECH-50")]
    [InlineData("0.1.0")]
    [InlineData("[0.1.0, )")]
    [InlineData("[0.1.0, 0.2.0)")]
    [InlineData("[0.0.9]")]
    public void FirstPartyDependencyThatIsNotTheExactVersion_Fails(string range)
    {
        var core = Nuspec.Package(version: "0.1.0");
        var store = Nuspec.Package(id: "Bellhop.PostgreSql", version: "0.1.0", groups:
        [
            ("net10.0", [("Bellhop", range)]),
        ]);

        PackageRules.VersionViolations([core, store]).Should().ContainSingle().Which.Should().Contain("must be exactly \"[0.1.0]\"");
    }

    [Fact]
    [Trait("Req", "TECH-50")]
    public void ThirdPartyDependencyWithAMinimumVersion_IsAllowed()
    {
        var store = Nuspec.Package(id: "Bellhop.PostgreSql", groups: [("net10.0", [("Npgsql", "9.0.0")])]);

        PackageRules.VersionViolations([store]).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-124")]
    [InlineData("Bellhop", true)]
    [InlineData("Bellhop.PostgreSql", true)]
    [InlineData("Bellhop.Storage.Conformance", true)]
    [InlineData("Bellhop.", false)]
    [InlineData("bellhop", false)]
    [InlineData("Bellhop.postgres", false)]
    [InlineData("BellhopPostgres", false)]
    [InlineData("Acme.Bellhop", false)]
    public void PackageId_MustBeBellhopOrBellhopArea(string id, bool valid) =>
        PackageRules.PackageIdViolations(Nuspec.Package(id: id)).Should().HaveCount(valid ? 0 : 1);

    [Fact]
    [Trait("Req", "TECH-124")]
    public void PublicTypeOutsideBellhop_Fails()
    {
        PublicType[] types =
        [
            new("Bellhop", "IJob", false),
            new("Bellhop.Storage", "IJobStore", false),
            new("Acme.Jobs", "Helper", false),
            new("BellhopExtras", "Thing", false),
        ];

        PackageRules.NamespaceViolations("Bellhop", types).Should().HaveCount(2);
    }

    [Theory]
    [Trait("Req", "TECH-124")]
    [InlineData("Microsoft.Extensions.DependencyInjection", "BellhopServiceCollectionExtensions", true, true)]
    [InlineData("Microsoft.AspNetCore.Builder", "BellhopDashboardEndpointRouteBuilderExtensions", true, true)]
    [InlineData("Microsoft.Extensions.DependencyInjection", "BellhopServiceCollectionExtensions", false, false)]
    [InlineData("Microsoft.Extensions.DependencyInjection", "BellhopRegistrar", true, false)]
    [InlineData("Microsoft.Extensions.Logging", "BellhopLoggingExtensions", true, false)]
    public void RegistrationExtensionClasses_MayLiveInTheNamespacesTheyExtend(string ns, string name, bool isStatic, bool allowed) =>
        PackageRules.NamespaceViolations("Bellhop", [new PublicType(ns, name, isStatic)]).Should().HaveCount(allowed ? 0 : 1);

    [Theory]
    [Trait("Req", "NFR-37")]
    [InlineData(null)]
    [InlineData("Apache-2.0")]
    [InlineData("MIT OR Apache-2.0")]
    public void PackageNotDeclaringMit_Fails(string? license) =>
        PackageRules.LicenseViolations(Nuspec.Package(license: license)).Should().ContainSingle();
}
