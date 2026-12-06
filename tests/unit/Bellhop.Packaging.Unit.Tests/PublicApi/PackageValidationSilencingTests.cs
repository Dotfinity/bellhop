using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.PublicApi;

/// <summary>
/// Package validation cannot be silenced: no suppression file under src/, no ApiCompatSuppressionFile, and no CPnnnn id
/// in NoWarn or WarningsNotAsErrors of a file the packages are built with. The rule is proved on files in memory.
/// </summary>
public sealed class PackageValidationSilencingTests
{
    private static readonly string[] _buildOutput = ["bin", "obj"];

    private static readonly string[] _msBuildExtensions = [".csproj", ".props", ".targets"];

    // The repository root's files, which src/Directory.Build.props and .targets import.
    private static readonly string[] _rootMsBuildFiles = ["Directory.Build.props", "Directory.Build.targets"];

    private const string _project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <NoWarn>$(NoWarn);CA1062</NoWarn>
            <WarningsNotAsErrors>$(WarningsNotAsErrors);NU1901</WarningsNotAsErrors>
          </PropertyGroup>
        </Project>
        """;

    private static string Relative(string path) => Path.GetRelativePath(Repository.Root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static bool IsBuildOutput(string relative) => relative.Split('/').Any(part => _buildOutput.Contains(part, StringComparer.OrdinalIgnoreCase));

    [Fact]
    [Trait("Req", "NFR-20")]
    public void TheRepository_DoesNotSilencePackageValidation()
    {
        var src = Path.Combine(Repository.Root, "src");
        var srcFiles = Directory.GetFiles(src, "*", SearchOption.AllDirectories).Select(Relative).Where(path => !IsBuildOutput(path)).ToList();
        var msbuildFiles = srcFiles.Where(path => _msBuildExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .Concat(_rootMsBuildFiles.Where(path => File.Exists(Path.Combine(Repository.Root, path))))
            .ToDictionary(path => path, path => File.ReadAllText(Path.Combine(Repository.Root, path)), StringComparer.Ordinal);

        msbuildFiles.Keys.Should().Contain(["src/Directory.Build.props", "src/Directory.Build.targets", "src/Bellhop/Bellhop.csproj", "Directory.Build.props"],
            "the check reads the files the packages are built with");
        PackageValidationSilencing.Violations(msbuildFiles, srcFiles).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    public void OtherWarningsInNoWarnAndWarningsNotAsErrors_AreAccepted() =>
        PackageValidationSilencing.Violations(new Dictionary<string, string> { ["src/A/A.csproj"] = _project }, ["src/A/A.csproj", "src/A/Thing.cs"])
            .Should().BeEmpty();

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("src/A/CompatibilitySuppressions.xml")]
    [InlineData("src/A/Nested/compatibilitysuppressions.xml")]
    public void ASuppressionFileUnderSrc_IsRefused(string file) =>
        PackageValidationSilencing.Violations(new Dictionary<string, string>(), ["src/A/A.csproj", file]).Should().ContainSingle()
            .Which.Should().StartWith($"{file} suppresses differences package validation found");

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("<NoWarn>$(NoWarn);CA1062</NoWarn>", "<NoWarn>$(NoWarn);CA1062;CP0002</NoWarn>", "puts CP0002 in NoWarn")]
    [InlineData("<NoWarn>$(NoWarn);CA1062</NoWarn>", "<NoWarn>$(NoWarn);cp0001;CP0009</NoWarn>", "puts cp0001, CP0009 in NoWarn")]
    [InlineData("<WarningsNotAsErrors>$(WarningsNotAsErrors);NU1901</WarningsNotAsErrors>", "<WarningsNotAsErrors>$(WarningsNotAsErrors);NU1901;CP0003</WarningsNotAsErrors>", "puts CP0003 in WarningsNotAsErrors")]
    [InlineData("</PropertyGroup>", "<ApiCompatSuppressionFile>api.xml</ApiCompatSuppressionFile></PropertyGroup>", "names the suppression file api.xml with ApiCompatSuppressionFile")]
    [InlineData("</PropertyGroup>", "</PropertyGroup><ItemGroup><ApiCompatSuppressionFile Include=\"shared.xml\" /></ItemGroup>", "names the suppression file shared.xml with ApiCompatSuppressionFile")]
    public void AProjectThatSilencesPackageValidation_IsRefused(string old, string replacement, string expected)
    {
        _project.Should().Contain(old);
        var files = new Dictionary<string, string> { ["src/A/A.csproj"] = _project.Replace(old, replacement, StringComparison.Ordinal) };

        PackageValidationSilencing.Violations(files, ["src/A/A.csproj"]).Should().ContainSingle().Which.Should().StartWith($"src/A/A.csproj {expected}");
    }
}
