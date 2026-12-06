using System.IO.Compression;
using Bellhop.Packaging.Tests.Dependencies;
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
    [Trait("Req", "TECH-1")]
    public void EveryPackage_TargetsEverySupportedFramework() =>
        Packages.SelectMany(PackageRules.MissingFrameworks).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-1")]
    public void NoPackage_TargetsAnUnsupportedFramework() =>
        Packages.SelectMany(PackageRules.UnsupportedFrameworks).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-2")]
    public void NoPackage_TargetsNetFramework() =>
        Packages.SelectMany(PackageRules.NetFrameworkTargets).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-50")]
    public void EveryPackage_HasOneVersionAndExactFirstPartyDependencies() =>
        PackageRules.VersionViolations(Packages).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-124")]
    public void EveryPackageId_IsBellhopOrBellhopArea() =>
        Packages.SelectMany(PackageRules.PackageIdViolations).Should().BeEmpty();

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
    [Trait("Req", "NFR-37")]
    public void EveryPackage_DeclaresMit() =>
        Packages.SelectMany(PackageRules.LicenseViolations).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-8")]
    [Trait("Req", "TECH-9")]
    public void CorePackage_DependsOnlyOnTheBclAndMicrosoftExtensions()
    {
        var core = Repository.PackableProjects.Single(p => Path.GetFileNameWithoutExtension(p) == "Bellhop");

        DependencyAudit.CoreViolations(RuntimeDependenciesOf(core)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "TECH-98")]
    [Trait("Req", "TECH-99")]
    public void NoPackage_ReferencesOpenTelemetry_AndNoneExportsToPrometheus()
    {
        static bool IsTelemetryPackage(string id) =>
            id.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase) || id.Contains("Prometheus", StringComparison.OrdinalIgnoreCase);

        Packages.Select(p => p.Id).Where(IsTelemetryPackage).Should().BeEmpty("traces and metrics come from the core, through the standard exporters");
        Repository.PackableProjects
            .SelectMany(p => RuntimeDependenciesOf(p).Packages.Where(d => IsTelemetryPackage(d.Id)).Select(d => $"{Path.GetFileNameWithoutExtension(p)} -> {d.Id}"))
            .Should().BeEmpty("the core emits through the BCL's ActivitySource and Meter, and the application adds the OpenTelemetry SDK");
    }

    [Fact]
    [Trait("Req", "TECH-51")]
    public void NoPackage_DependsOnADistributedLockLibrary() =>
        Repository.PackableProjects
            .SelectMany(p => DependencyAudit.LockLibraryViolations(Path.GetFileNameWithoutExtension(p), RuntimeDependenciesOf(p)))
            .Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-36")]
    [Trait("Req", "TECH-48")]
    public void NoPackage_DependsOnEntityFrameworkCoreOrDapper() =>
        Repository.PackableProjects
            .SelectMany(p => DependencyAudit.DataAccessViolations(Path.GetFileNameWithoutExtension(p), RuntimeDependenciesOf(p)))
            .Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "TECH-50")]
    [Trait("Req", "TECH-9")]
    [Trait("Req", "TECH-48")]
    public void EntityFrameworkCorePackage_ShipsOnEfCoreAndTheCoreAtItsOwnVersion_AndNoOtherPackageDependsOnEither()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == DependencyAudit.EntityFrameworkCorePackage).Subject;

        package.Dependencies.Select(d => d.Id).Should().Contain("Microsoft.EntityFrameworkCore.Relational");
        package.Dependencies.Where(d => d.Id == "Bellhop").Should().NotBeEmpty()
            .And.OnlyContain(d => d.VersionRange == $"[{package.Version}]", "first-party packages pin each other exactly");
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.EntityFrameworkCore.dll", StringComparison.Ordinal));
        Packages.Where(p => p.Id != package.Id)
            .SelectMany(p => p.Dependencies
                .Where(d => d.Id == package.Id || d.Id.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase))
                .Select(d => $"{p.Id} -> {d.Id}"))
            .Should().BeEmpty("only an application that installs the package gets Entity Framework Core");
    }

    [Fact]
    [Trait("Req", "TECH-89")]
    public void NoPackage_DependsOnSignalR_AndTheDashboardsNuspecNamesNone()
    {
        Repository.PackableProjects
            .SelectMany(p => DependencyAudit.SignalRViolations(Path.GetFileNameWithoutExtension(p), RuntimeDependenciesOf(p)))
            .Should().BeEmpty();

        var dashboard = Packages.Should().ContainSingle(p => p.Id == "Bellhop.Dashboard").Subject;
        dashboard.Dependencies.Select(d => d.Id).Should().NotContain(id => id.Contains("SignalR", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-124")]
    public void PostgreSqlStore_ShipsAsBellhopPostgreSql_OnNpgsqlAndTheCore()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == "Bellhop.PostgreSql").Subject;

        package.Dependencies.Select(d => d.Id).Should().Contain(["Bellhop", "Npgsql"]);
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.PostgreSql.dll", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    [Trait("Req", "TECH-70")]
    [Trait("Req", "TECH-124")]
    [Trait("Req", "TECH-50")]
    public void RedisStore_ShipsAsBellhopRedis_OnTheCoreAtItsOwnVersion_AndStackExchangeRedisFrom3_4_20()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == DependencyAudit.RedisPackage).Subject;

        package.Dependencies.Where(d => d.Id == "Bellhop").Should().NotBeEmpty()
            .And.OnlyContain(d => d.VersionRange == $"[{package.Version}]", "first-party packages pin each other exactly");
        package.Dependencies.Where(d => d.Id == DependencyAudit.RedisClient).Should().NotBeEmpty()
            .And.OnlyContain(d => DependencyAudit.IsAtLeast(DependencyAudit.LowerBound(d.VersionRange), DependencyAudit.RedisClientMinimum));
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.Redis.dll", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    public void RedisStore_ResolvesStackExchangeRedisFrom3_4_20_AndNoOtherClient_AndNoOtherPackageDependsOnARedisClient() =>
        Repository.PackableProjects
            .SelectMany(p => DependencyAudit.RedisClientViolations(Path.GetFileNameWithoutExtension(p), RuntimeDependenciesOf(p)))
            .Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-42")]
    [Trait("Req", "TECH-124")]
    public void SqliteStore_ShipsAsBellhopSqlite_OnMicrosoftDataSqliteAndTheCore()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == "Bellhop.Sqlite").Subject;

        package.Dependencies.Select(d => d.Id).Should().Contain(["Bellhop", "Microsoft.Data.Sqlite"]);
        package.Dependencies.Select(d => d.Id).Should().NotContain(
            id => id.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase) || id.StartsWith("Dapper", StringComparison.OrdinalIgnoreCase),
            "the store is plain ADO.NET");
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.Sqlite.dll", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-124")]
    [Trait("Req", "TECH-36")]
    public void SqlServerStore_ShipsAsBellhopSqlServer_OnMicrosoftDataSqlClientAndTheCore()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == "Bellhop.SqlServer").Subject;

        package.Dependencies.Select(d => d.Id).Should().Contain(["Bellhop", "Microsoft.Data.SqlClient"]);
        package.Dependencies.Select(d => d.Id).Should().NotContain(
            id => id.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase) || id.StartsWith("Dapper", StringComparison.OrdinalIgnoreCase),
            "the store is plain ADO.NET");
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.SqlServer.dll", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "TECH-103")]
    [Trait("Req", "TECH-124")]
    [Trait("Req", "TECH-50")]
    public void TestingPackage_ShipsAsBellhopTesting_OnTheCoreAtItsOwnVersion_AndThePackageThatShipsFakeTimeProvider()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == "Bellhop.Testing").Subject;

        // One dependency group per target, each on the core at exactly this version.
        package.Dependencies.Where(d => d.Id == "Bellhop").Select(d => (d.TargetFramework, d.VersionRange))
            .Should().BeEquivalentTo(PackageRules.RequiredFrameworks.Select(f => (f, $"[{package.Version}]")));
        package.Dependencies.Select(d => d.Id).Should().Contain("Microsoft.Extensions.TimeProvider.Testing");
        package.Dependencies.Select(d => d.Id).Should().NotContain(
            id => id.Contains("Assertions", StringComparison.Ordinal) || id.StartsWith("xunit", StringComparison.Ordinal),
            "a test project brings its own assertion library and test framework");
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.Testing.dll", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-124")]
    [Trait("Req", "TECH-50")]
    public void ConformancePackage_ShipsAsBellhopStorageConformance_OnTheCoreAtItsOwnVersion_AndTheLibraryPartsOfXunitV3()
    {
        var package = Packages.Should().ContainSingle(p => p.Id == "Bellhop.Storage.Conformance").Subject;

        // One dependency group per target, each on the core at exactly this version.
        package.Dependencies.Where(d => d.Id == "Bellhop").Select(d => (d.TargetFramework, d.VersionRange))
            .Should().BeEquivalentTo(PackageRules.RequiredFrameworks.Select(f => (f, $"[{package.Version}]")));
        package.Dependencies.Select(d => d.Id).Should().Contain(["xunit.v3.extensibility.core", "xunit.v3.assert"]);
        package.Dependencies.Select(d => d.Id).Should().NotContain(
            "xunit.v3", "the store's test project brings the runner, as the package's tests run only in an xUnit v3 project");
        package.AssemblyEntries.Should().Contain(e => e.EndsWith("/Bellhop.Storage.Conformance.dll", StringComparison.Ordinal));
    }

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

    private static RuntimeDependencies RuntimeDependenciesOf(string project)
    {
        var path = Repository.AssetsFile(project);
        File.Exists(path).Should().BeTrue($"{project} must be restored before the audit; {path} is missing");

        var json = File.ReadAllText(path);
        return DependencyAudit.ReadRuntimeDependencies(json, DependencyAudit.AuthorsFromPackageFolders(json));
    }
}
