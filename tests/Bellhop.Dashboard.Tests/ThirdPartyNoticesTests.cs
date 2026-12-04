namespace Bellhop.Dashboard.Tests;

/// <summary>
/// THIRD-PARTY-NOTICES.txt, which the package ships, has an entry for every npm package the dashboard's front end
/// bundles; the rule is proved on small manifests too, so the real check cannot pass by reading nothing.
/// </summary>
public sealed class ThirdPartyNoticesTests
{
    private const string Manifest = """
        {
          "dependencies": { "a": "1.0.0", "@scope/c": "3.0.0" },
          "devDependencies": { "d": "4.0.0" }
        }
        """;

    private const string Lock = """
        {
          "lockfileVersion": 3,
          "packages": {
            "": { "dependencies": { "a": "1.0.0", "@scope/c": "3.0.0" }, "devDependencies": { "d": "4.0.0" } },
            "node_modules/a": { "version": "1.0.0", "license": "MIT", "dependencies": { "b": "^2.0.0" }, "peerDependencies": { "p": "*" } },
            "node_modules/a/node_modules/b": { "version": "2.1.0", "license": "ISC" },
            "node_modules/b": { "version": "1.0.0", "license": "MIT" },
            "node_modules/@scope/c": { "version": "3.0.0", "license": "Apache-2.0" },
            "node_modules/d": { "version": "4.0.0", "license": "MIT", "dev": true },
            "node_modules/p": { "version": "5.0.0", "license": "MIT" }
          }
        }
        """;

    private const string Notices = """
        Notices

        ==========
        a 1.0.0 (MIT)
        ==========

        The licence.

        ==========
        b 2.1.0 (ISC)
        ==========

        The licence.

        ==========
        @scope/c 3.0.0 (Apache-2.0)
        ==========

        The licence.
        """;

    [Fact]
    [Trait("Req", "NFR-37")]
    [Trait("Req", "TECH-91")]
    public void TheRepositorysNotices_HaveAnEntryForEveryPackageTheDashboardBundles()
    {
        var packageJson = File.ReadAllText(Path.Combine(DashboardSources.Ui, "package.json"));
        var packageLock = File.ReadAllText(Path.Combine(DashboardSources.Ui, "package-lock.json"));
        File.Exists(DashboardSources.Notices).Should().BeTrue("the package ships {0} from the repository's root", ThirdPartyNotices.FileName);
        var notices = File.ReadAllText(DashboardSources.Notices);

        var unresolved = new List<string>();
        ThirdPartyNotices.Bundled(packageJson, packageLock, unresolved).Select(p => p.Name).Should().Contain(
            ["react", "react-dom", "scheduler"], "the check follows the lockfile to the packages the dependencies bring");
        unresolved.Should().BeEmpty();
        ThirdPartyNotices.Violations(packageJson, packageLock, notices).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-37")]
    public void NoticesWithAnEntryForEachBundledPackage_AreAccepted_WithoutDevelopmentOrPeerDependencies() =>
        ThirdPartyNotices.Violations(Manifest, Lock, Notices).Should().BeEmpty("d is a development dependency and p only a peer");

    [Theory]
    [Trait("Req", "NFR-37")]
    [InlineData("a 1.0.0 (MIT)", "a 1.0.0, bundled into the dashboard, has no entry \"a 1.0.0 (MIT)\" in THIRD-PARTY-NOTICES.txt")]
    [InlineData("@scope/c 3.0.0 (Apache-2.0)", "@scope/c 3.0.0, bundled into the dashboard, has no entry")]
    [InlineData("b 2.1.0 (ISC)", "b 2.1.0, bundled into the dashboard, has no entry \"b 2.1.0 (ISC)\"")]
    public void NoticesWithoutABundledPackage_AreRefused_NamingIt(string heading, string expected) =>
        ThirdPartyNotices.Violations(Manifest, Lock, Notices.Replace(heading, "Removed", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().StartWith(expected);

    [Theory]
    [Trait("Req", "NFR-37")]
    [InlineData("a 1.0.0 (MIT)", "a 0.9.0 (MIT)")]
    [InlineData("b 2.1.0 (ISC)", "b 1.0.0 (MIT)")]
    [InlineData("@scope/c 3.0.0 (Apache-2.0)", "@scope/c 3.0.0 (MIT)")]
    public void AnEntryForAnotherVersionOrLicence_IsRefused(string heading, string replacement) =>
        ThirdPartyNotices.Violations(Manifest, Lock, Notices.Replace(heading, replacement, StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Contain($"has no entry \"{heading}\"");

    [Fact]
    [Trait("Req", "NFR-37")]
    public void ADependencyTheLockfileDoesNotResolve_IsRefused()
    {
        var manifest = Manifest.Replace("\"a\": \"1.0.0\"", "\"a\": \"1.0.0\", \"missing\": \"1.0.0\"", StringComparison.Ordinal);

        ThirdPartyNotices.Violations(manifest, Lock, Notices).Should().ContainSingle()
            .Which.Should().Be("package-lock.json resolves no missing; run npm install in the dashboard UI.");
    }
}
