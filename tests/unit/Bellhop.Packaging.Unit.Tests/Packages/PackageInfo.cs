using System.IO.Compression;
using System.Xml.Linq;

namespace Bellhop.Packaging.Tests.Packages;

public sealed class PackageInfo
{
    private PackageInfo(string id, string version, IReadOnlyList<PackageDependency> dependencies, IReadOnlyList<string> assemblyEntries)
    {
        Id = id;
        Version = version;
        Dependencies = dependencies;
        AssemblyEntries = assemblyEntries;
    }

    public string Id { get; }

    public string Version { get; }

    public IReadOnlyList<PackageDependency> Dependencies { get; }

    public IReadOnlyList<string> AssemblyEntries { get; }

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

        var dependencies = metadata.Descendants().Where(e => e.Name.LocalName == "dependencies").Elements().Where(e => e.Name.LocalName == "group")
            .SelectMany(g => g.Elements().Where(e => e.Name.LocalName == "dependency").Select(d => new PackageDependency(
                g.Attribute("targetFramework")?.Value ?? "any",
                d.Attribute("id")?.Value ?? string.Empty,
                d.Attribute("version")?.Value ?? string.Empty)))
            .ToList();

        var assemblies = entryPaths
            .Select(p => p.Replace('\\', '/'))
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return new PackageInfo(Required("id"), Required("version"), dependencies, assemblies);
    }
}
