using System.Xml.Linq;

namespace Bellhop.Packaging.Tests.Packages;

internal static class Nuspec
{
    private static readonly XNamespace _ns = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd";

    public static PackageInfo Package(
        string id = "Bellhop",
        string version = "0.1.0-preview.1",
        string? license = "MIT",
        string[]? libFrameworks = null,
        (string Framework, (string Id, string Version)[] Dependencies)[]? groups = null,
        string[]? frameworkReferences = null)
    {
        libFrameworks ??= ["net10.0", "net11.0"];
        groups ??= libFrameworks.Select(f => (f, Array.Empty<(string, string)>())).ToArray();

        var metadata = new XElement(_ns + "metadata",
            new XElement(_ns + "id", id),
            new XElement(_ns + "version", version),
            license is null ? null : new XElement(_ns + "license", new XAttribute("type", "expression"), license),
            new XElement(_ns + "dependencies", groups.Select(g => new XElement(_ns + "group",
                new XAttribute("targetFramework", g.Framework),
                g.Dependencies.Select(d => new XElement(_ns + "dependency", new XAttribute("id", d.Id), new XAttribute("version", d.Version)))))),
            frameworkReferences is null ? null : new XElement(_ns + "frameworkReferences",
                new XElement(_ns + "group", new XAttribute("targetFramework", libFrameworks[0]),
                    frameworkReferences.Select(r => new XElement(_ns + "frameworkReference", new XAttribute("name", r))))));

        var document = new XDocument(new XElement(_ns + "package", metadata));
        var entries = libFrameworks.Select(f => $"lib/{f}/{id}.dll").Append($"{id}.nuspec");

        return PackageInfo.Parse(document.ToString(), entries);
    }
}
