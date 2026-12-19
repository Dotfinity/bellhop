using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Packaging.Tests.Packages;

public sealed class PackageRulesTests
{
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
}
