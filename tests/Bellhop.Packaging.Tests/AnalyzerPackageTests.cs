using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Bellhop.Packaging.Tests;

/// <summary>The analyzers travel inside the core package, reach the applications that install it, and add it no dependency.</summary>
public sealed partial class AnalyzerPackageTests(PackedPackages packed) : IClassFixture<PackedPackages>
{
    private const string AnalyzerEntry = "analyzers/dotnet/cs/Bellhop.Analyzers.dll";

    // What the compiler that loads an analyzer provides; an assembly referenced beyond these would not load.
    private static readonly string[] CompilerAssemblies =
        ["netstandard", "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp", "System.Collections.Immutable", "System.Memory"];

    [Fact]
    [Trait("Req", "TECH-112")]
    [Trait("Req", "TECH-8")]
    public void CorePackage_CarriesTheAnalyzersForCSharp_AndNoPackageCarriesThemAnywhereElse()
    {
        var core = Package("Bellhop");

        core.AssemblyEntries.Should().Contain(AnalyzerEntry);
        packed.Packages.Values.SelectMany(p => p.AssemblyEntries.Select(e => (p.Id, Entry: e)))
            .Where(e => e.Entry.EndsWith("/Bellhop.Analyzers.dll", StringComparison.Ordinal))
            .Should().Equal([("Bellhop", AnalyzerEntry)], "the analyzers must not reach lib/, where they would be referenced at run time");
        core.Dependencies.Select(d => d.Id).Should().NotContain(
            id => id.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || id == "Bellhop.Analyzers",
            "the compiler brings its own Roslyn, and the analyzers are inside the package");
    }

    [Fact]
    [Trait("Req", "TECH-112")]
    public void AnalyzerAssembly_ReferencesOnlyWhatTheOldestSupportedSdksCompilerProvides()
    {
        var path = packed.Packages.Single(p => p.Value.Id == "Bellhop").Key;
        using var zip = ZipFile.OpenRead(path);
        using var buffer = new MemoryStream();
        using (var entry = zip.GetEntry(AnalyzerEntry)!.Open())
        {
            entry.CopyTo(buffer);
        }

        buffer.Position = 0;
        using var pe = new PEReader(buffer);
        var reader = pe.GetMetadataReader();
        var references = reader.AssemblyReferences
            .Select(h => reader.GetAssemblyReference(h))
            .Select(r => (Name: reader.GetString(r.Name), r.Version))
            .ToList();

        references.Select(r => r.Name).Should().BeSubsetOf(CompilerAssemblies);
        references.Where(r => r.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
            .Should().AllSatisfy(r => r.Version.Should().BeLessThanOrEqualTo(new Version(5, 0, 0, 0), "the .NET 10.0.100 SDK ships Roslyn 5.0"));
    }

    [Theory]
    [Trait("Req", "TECH-112")]
    [InlineData("Bellhop.PostgreSql")]
    [InlineData("Bellhop.Redis")]
    [InlineData("Bellhop.Sqlite")]
    [InlineData("Bellhop.SqlServer")]
    [InlineData("Bellhop.Dashboard")]
    [InlineData("Bellhop.EntityFrameworkCore")]
    public void PackageAnApplicationInstallsInsteadOfTheCore_PassesTheAnalyzersOn(string id)
    {
        var dependency = NuspecDependencies(id).Single(d => (string?)d.Attribute("id") == "Bellhop");

        // With no exclude NuGet assumes Build,Analyzers, so the attribute must be there and leave analyzers out of it.
        var exclude = dependency.Attribute("exclude")?.Value;
        exclude.Should().NotBeNull("a dependency without exclude keeps its analyzers back");
        exclude!.Split(',').Should().NotContain(
            asset => asset.Trim().Equals("Analyzers", StringComparison.OrdinalIgnoreCase),
            "NuGet keeps a dependency's analyzers back unless the package lets them through");
    }

    [Theory]
    [Trait("Req", "TECH-107")]
    [Trait("Req", "TECH-112")]
    [InlineData("Bellhop.PostgreSql")]
    [InlineData("Bellhop.Redis")]
    [InlineData("Bellhop.Sqlite")]
    [InlineData("Bellhop.SqlServer")]
    [InlineData("Bellhop.Dashboard")]
    [InlineData("Bellhop.EntityFrameworkCore")]
    public async Task ApplicationThatInstallsOnlyAPackageOnTheCore_GetsTheAnalyzersWhenItBuilds(string id)
    {
        var root = Directory.CreateTempSubdirectory("bellhop-analyzers-").FullName;
        try
        {
            WriteApplication(root, id, Package(id).Version, "public sealed record Unnamed : Bellhop.Jobs.IJob;\n");

            var (exitCode, output) = await BuildAsync(root);

            Reported(output).Should().Equal([(1, "warning", "BELLHOP001")], "the core's analyzers reach the application; the output was:{0}{1}", Environment.NewLine, output);
            exitCode.Should().Be(0);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Req", "TECH-107")]
    [Trait("Req", "TECH-108")]
    [Trait("Req", "TECH-109")]
    [Trait("Req", "TECH-110")]
    [Trait("Req", "TECH-111")]
    [Trait("Req", "TECH-112")]
    public async Task ApplicationThatReferencesOnlyThePackedCorePackage_GetsEachDiagnosticWhenItBuilds()
    {
        var version = Package("Bellhop").Version;
        var root = Directory.CreateTempSubdirectory("bellhop-analyzers-").FullName;
        try
        {
            WriteApplication(root, "Bellhop", version, Program);

            var (exitCode, output) = await BuildAsync(root);

            Reported(output).Should().Equal(
                [(11, "warning", "BELLHOP001"), (11, "warning", "BELLHOP002"), (13, "warning", "BELLHOP003"), (19, "warning", "BELLHOP004"), (22, "error", "BELLHOP005")],
                "each analyzer reports on the application's build; the output was:{0}{1}",
                Environment.NewLine,
                output);
            exitCode.Should().NotBe(0, "an invalid schedule is an error");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Line numbers matter: the test expects each diagnostic on its line.
    private const string Program = """
        using Bellhop.Attributes;
        using Bellhop.Jobs;
        using Microsoft.Extensions.DependencyInjection;

        public static class Startup
        {
            public static IServiceCollection Configure(IServiceCollection services) =>
                services.AddBellhop(b => b.AddJob<Callback, CallbackHandler>().AddJob<Cleanup, CleanupHandler>());
        }

        public sealed record Unnamed : IJob;
        [JobName("orphan")] public sealed record Orphan : IJob;
        public sealed class OrphanHandler : IJobHandler<Orphan>
        {
            public Task HandleAsync(Orphan job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
        }

        [JobName("callback")]
        public sealed record Callback(Action Run) : IJob;
        public sealed class CallbackHandler : IJobHandler<Callback> { public Task HandleAsync(Callback job, JobContext ctx, CancellationToken ct) => Task.CompletedTask; }

        [JobName("cleanup"), Recurring("cleanup", "61 * * * *")] public sealed record Cleanup : IJob;
        public sealed class CleanupHandler : IJobHandler<Cleanup> { public Task HandleAsync(Cleanup job, JobContext ctx, CancellationToken ct) => Task.CompletedTask; }
        """;

    // Outside the repository, with no Directory.Build or package files above it read, and the packed packages as the
    // only source of Bellhop.
    private void WriteApplication(string root, string package, string version, string program)
    {
        File.Copy(Path.Combine(Repository.Root, "global.json"), Path.Combine(root, "global.json"));
        File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n");
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />\n");
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), "<Project />\n");
        File.WriteAllText(Path.Combine(root, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="bellhop-packed" value="{SecurityElement.Escape(packed.Directory)}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="bellhop-packed">
                  <package pattern="Bellhop" />
                  <package pattern="Bellhop.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        File.WriteAllText(Path.Combine(root, "Application.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="{package}" Version="{version}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "Program.cs"), program);
    }

    // Its own package folder, so no Bellhop package cached by an earlier pack of the same version is used.
    private static async Task<(int ExitCode, string Output)> BuildAsync(string root)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "build", Path.Combine(root, "Application.csproj"), "-c", "Release", "--disable-build-servers", "-nologo" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
            Environment =
            {
                ["NUGET_PACKAGES"] = Path.Combine(root, "packages"),
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_NOLOGO"] = "1",
            },
        };

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet build.");
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await stdout + await stderr);
    }

    private static List<(int Line, string Severity, string Id)> Reported(string output) =>
        [.. BuildDiagnostic().Matches(output)
            .Select(m => (int.Parse(m.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups["severity"].Value, m.Groups["id"].Value))
            .Distinct()
            .Order()];

    private PackageInfo Package(string id) => packed.Packages.Values.Should().ContainSingle(p => p.Id == id).Subject;

    private List<XElement> NuspecDependencies(string id)
    {
        var path = packed.Packages.Single(p => p.Value.Id == id).Key;
        using var zip = ZipFile.OpenRead(path);
        using var nuspec = zip.Entries.Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).Open();
        return [.. XDocument.Load(nuspec).Descendants().Where(e => e.Name.LocalName == "dependency")];
    }

    [GeneratedRegex(@"Program\.cs\((?<line>\d+),\d+\): (?<severity>warning|error) (?<id>BELLHOP\d{3})")]
    private static partial Regex BuildDiagnostic();
}
