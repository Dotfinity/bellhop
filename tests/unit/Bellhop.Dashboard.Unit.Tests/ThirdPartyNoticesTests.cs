namespace Bellhop.Dashboard.Tests;

/// <summary>
/// THIRD-PARTY-NOTICES.txt, which the package ships, has an entry for every npm package whose code the dashboard's
/// built front end holds; the rule is proved on small manifests too, so the real check cannot pass by reading nothing.
/// </summary>
public sealed class ThirdPartyNoticesTests
{
    private const string _manifest = """
        {
          "dependencies": { "a": "1.0.0", "@scope/c": "3.0.0" },
          "devDependencies": { "d": "4.0.0", "t": "8.0.0" }
        }
        """;

    // a's b is nested under a, and b's e resolves to the copy nested under a, not the root's.
    private const string _lock = """
        {
          "lockfileVersion": 3,
          "packages": {
            "": { "dependencies": { "a": "1.0.0", "@scope/c": "3.0.0" }, "devDependencies": { "d": "4.0.0", "t": "8.0.0" } },
            "node_modules/a": {
              "version": "1.0.0", "license": "MIT", "dependencies": { "b": "^2.0.0" },
              "peerDependencies": { "p": "*", "q": "*" }, "peerDependenciesMeta": { "q": { "optional": true } }
            },
            "node_modules/a/node_modules/b": { "version": "2.1.0", "license": "ISC", "dependencies": { "e": "^6.0.0" } },
            "node_modules/a/node_modules/e": { "version": "6.0.0", "license": "MIT" },
            "node_modules/b": { "version": "1.0.0", "license": "MIT" },
            "node_modules/e": { "version": "7.0.0", "license": "MIT" },
            "node_modules/@scope/c": { "version": "3.0.0", "license": "Apache-2.0", "optionalDependencies": { "o": "1.0.0" } },
            "node_modules/d": { "version": "4.0.0", "license": "MIT", "dev": true },
            "node_modules/p": { "version": "5.0.0", "license": "MIT" },
            "node_modules/q": { "version": "9.0.0", "license": "MIT" },
            "node_modules/t": { "version": "8.0.0", "license": "MIT", "dev": true, "dependencies": { "u": "1.0.0" } },
            "node_modules/u": { "version": "1.0.0", "license": "MIT", "dev": true }
          }
        }
        """;

    private const string _notices = """
        Notices

          - a 1.0.0 (MIT), listed here and below

        ==========
        a 1.0.0 (MIT)
        ==========

        The licence.

        ==========
        b 2.1.0 (ISC)
        ==========

        ==========
        e 6.0.0 (MIT)
        ==========

        ==========
        p 5.0.0 (MIT)
        ==========

        ==========
        @scope/c 3.0.0 (Apache-2.0)
        ==========

        ==========
        t 8.0.0 (MIT)
        ==========
        """;

    private static readonly string[] _tools = ["t"];

    [Fact]
    [Trait("Req", "NFR-37")]
    [Trait("Req", "TECH-91")]
    public void TheRepositorysNotices_HaveAnEntryForEveryPackageTheDashboardBundles()
    {
        var packageJson = File.ReadAllText(Path.Combine(DashboardSources.Ui, "package.json"));
        var packageLock = File.ReadAllText(Path.Combine(DashboardSources.Ui, "package-lock.json"));
        File.Exists(DashboardSources.Notices).Should().BeTrue("the package ships {0} from the repository's root", ThirdPartyNotices.FileName);
        var notices = File.ReadAllText(DashboardSources.Notices);

        var (packages, unresolved) = ThirdPartyNotices.Bundled(packageJson, packageLock, ThirdPartyNotices.GeneratingTools);
        packages.Select(p => p.Name).Should().Contain(
            ["react", "react-dom", "scheduler", "tailwindcss", "rolldown"], "the check follows the lockfile to what the dependencies bring, and adds the build tools");
        unresolved.Should().BeEmpty();
        ThirdPartyNotices.Violations(packageJson, packageLock, notices, ThirdPartyNotices.GeneratingTools).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-37")]
    public void NoticesWithAnEntryForEachBundledPackage_AreAccepted() =>
        ThirdPartyNotices.Violations(_manifest, _lock, _notices, _tools).Should().BeEmpty(
            "d is a development dependency, q an optional peer, o an optional dependency not installed, u what the tool t runs on, and the root's b and e are not a's");

    [Theory]
    [Trait("Req", "NFR-37")]
    [InlineData("a 1.0.0 (MIT)\n", "a 1.0.0, bundled into the dashboard, has no entry \"a 1.0.0 (MIT)\" in THIRD-PARTY-NOTICES.txt")]
    [InlineData("@scope/c 3.0.0 (Apache-2.0)\n", "@scope/c 3.0.0, bundled into the dashboard, has no entry")]
    [InlineData("b 2.1.0 (ISC)\n", "b 2.1.0, bundled into the dashboard, has no entry \"b 2.1.0 (ISC)\"")]
    [InlineData("e 6.0.0 (MIT)\n", "e 6.0.0, bundled into the dashboard, has no entry \"e 6.0.0 (MIT)\"")]
    [InlineData("p 5.0.0 (MIT)\n", "p 5.0.0, bundled into the dashboard, has no entry")]
    [InlineData("t 8.0.0 (MIT)\n", "t 8.0.0, bundled into the dashboard, has no entry")]
    public void NoticesWithoutABundledPackage_AreRefused_NamingIt(string heading, string expected) =>
        ThirdPartyNotices.Violations(_manifest, _lock, Without(heading), _tools)
            .Should().ContainSingle().Which.Should().StartWith(expected);

    [Theory]
    [Trait("Req", "NFR-37")]
    [InlineData("a 1.0.0 (MIT)\n", "a 0.9.0 (MIT)\n")]
    [InlineData("b 2.1.0 (ISC)\n", "b 1.0.0 (MIT)\n")]
    [InlineData("e 6.0.0 (MIT)\n", "e 7.0.0 (MIT)\n")]
    [InlineData("@scope/c 3.0.0 (Apache-2.0)\n", "@scope/c 3.0.0 (MIT)\n")]
    public void AnEntryForAnotherVersionOrLicence_IsRefused(string heading, string replacement) =>
        ThirdPartyNotices.Violations(_manifest, _lock, _notices.ReplaceLineEndings("\n").Replace(heading, replacement, StringComparison.Ordinal), _tools)
            .Should().ContainSingle().Which.Should().Contain($"has no entry \"{heading.TrimEnd()}\"");

    [Fact]
    [Trait("Req", "NFR-37")]
    public void ADependencyTheLockfileDoesNotResolve_IsRefused()
    {
        var manifest = _manifest.Replace("\"a\": \"1.0.0\",", "\"a\": \"1.0.0\", \"missing\": \"1.0.0\",", StringComparison.Ordinal);

        ThirdPartyNotices.Violations(manifest, _lock, _notices, _tools).Should().ContainSingle()
            .Which.Should().Be("package-lock.json resolves no missing; run npm install in the dashboard UI.");
    }

    // Removes the heading line, leaving the summary line that mentions it, which is no heading.
    private static string Without(string heading) =>
        _notices.ReplaceLineEndings("\n").Replace("\n" + heading, "\n", StringComparison.Ordinal);
}
