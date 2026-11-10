using System.IO.Compression;
using System.Xml.Linq;

namespace Bellhop.Packaging.Tests;

public sealed record PackageDependency(string TargetFramework, string Id, string VersionRange);

public sealed class PackageInfo
{
    private PackageInfo(
        string id,
        string version,
        string? licenseExpression,
        IReadOnlyList<string> assetFrameworks,
        IReadOnlyList<string> dependencyGroupFrameworks,
        IReadOnlyList<PackageDependency> dependencies,
        IReadOnlyList<string> frameworkReferences,
        IReadOnlyList<string> assemblyEntries)
    {
        Id = id;
        Version = version;
        LicenseExpression = licenseExpression;
        AssetFrameworks = assetFrameworks;
        DependencyGroupFrameworks = dependencyGroupFrameworks;
        Dependencies = dependencies;
        FrameworkReferences = frameworkReferences;
        AssemblyEntries = assemblyEntries;
    }

    public string Id { get; }

    public string Version { get; }

    /// <summary>Null when the package declares no licence or a licence file instead of an expression.</summary>
    public string? LicenseExpression { get; }

    /// <summary>analyzers/ is left out: analyzers are netstandard2.0 for the compiler and are not package targets.</summary>
    public IReadOnlyList<string> AssetFrameworks { get; }

    public IReadOnlyList<string> DependencyGroupFrameworks { get; }

    public IReadOnlyList<PackageDependency> Dependencies { get; }

    public IReadOnlyList<string> FrameworkReferences { get; }

    public IReadOnlyList<string> AssemblyEntries { get; }

    public IEnumerable<string> AllFrameworks => AssetFrameworks.Concat(DependencyGroupFrameworks).Distinct(StringComparer.OrdinalIgnoreCase);

    public static PackageInfo Read(string nupkgPath)
    {
        using var zip = ZipFile.OpenRead(nupkgPath);
        var nuspecEntry = zip.Entries.SingleOrDefault(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"{nupkgPath} has no nuspec at its root.");

        string nuspec;
        using (var reader = new StreamReader(nuspecEntry.Open()))
        {
            nuspec = reader.ReadToEnd();
        }

        return Parse(nuspec, zip.Entries.Select(e => e.FullName));
    }

    public static PackageInfo Parse(string nuspecXml, IEnumerable<string> entryPaths)
    {
        var document = XDocument.Parse(nuspecXml);
        var metadata = document.Root?.Elements().SingleOrDefault(e => e.Name.LocalName == "metadata")
            ?? throw new InvalidDataException("The nuspec has no metadata element.");

        string Required(string name) =>
            metadata.Elements().SingleOrDefault(e => e.Name.LocalName == name)?.Value.Trim()
            ?? throw new InvalidDataException($"The nuspec has no {name}.");

        var license = metadata.Elements().SingleOrDefault(e => e.Name.LocalName == "license");
        var licenseExpression = license?.Attribute("type")?.Value == "expression" ? license.Value.Trim() : null;

        var dependencyGroups = metadata.Descendants().Where(e => e.Name.LocalName == "dependencies").Elements().Where(e => e.Name.LocalName == "group").ToList();
        var groupFrameworks = dependencyGroups
            .Select(g => g.Attribute("targetFramework")?.Value)
            .OfType<string>()
            .Select(NormalizeFramework)
            .ToList();

        var dependencies = dependencyGroups
            .SelectMany(g => g.Elements().Where(e => e.Name.LocalName == "dependency").Select(d => new PackageDependency(
                NormalizeFramework(g.Attribute("targetFramework")?.Value ?? "any"),
                d.Attribute("id")?.Value ?? string.Empty,
                d.Attribute("version")?.Value ?? string.Empty)))
            .ToList();

        var frameworkReferences = metadata.Descendants()
            .Where(e => e.Name.LocalName == "frameworkReference")
            .Select(e => e.Attribute("name")?.Value)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var paths = entryPaths.Select(p => p.Replace('\\', '/')).ToList();
        var assetFrameworks = paths
            .Select(p => p.Split('/'))
            .Select(AssetFramework)
            .OfType<string>()
            .Select(NormalizeFramework)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var assemblies = paths
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return new PackageInfo(Required("id"), Required("version"), licenseExpression, assetFrameworks, groupFrameworks, dependencies, frameworkReferences, assemblies);
    }

    private static string? AssetFramework(string[] parts) => parts switch
    {
        ["lib" or "ref" or "tools" or "build" or "buildTransitive", var framework, _, ..] => framework,
        ["runtimes", _, "lib", var framework, _, ..] => framework,
        _ => null,
    };

    /// <summary>.NETCoreApp,Version=v8.0 → net8.0; .NETFramework4.8 → net48.</summary>
    public static string NormalizeFramework(string framework)
    {
        var value = framework.Trim().Replace(",Version=v", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (value.StartsWith(".NETCoreApp", StringComparison.OrdinalIgnoreCase))
        {
            return "net" + value[".NETCoreApp".Length..];
        }

        if (value.StartsWith(".NETFramework", StringComparison.OrdinalIgnoreCase))
        {
            return "net" + value[".NETFramework".Length..].Replace(".", string.Empty, StringComparison.Ordinal);
        }

        if (value.StartsWith(".NETStandard", StringComparison.OrdinalIgnoreCase))
        {
            return "netstandard" + value[".NETStandard".Length..];
        }

        return value.ToLowerInvariant();
    }
}
