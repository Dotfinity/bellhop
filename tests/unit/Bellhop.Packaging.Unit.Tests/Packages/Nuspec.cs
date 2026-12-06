using System.Xml.Linq;

namespace Bellhop.Packaging.Tests.Packages;

internal static class Nuspec
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd";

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

        var metadata = new XElement(Ns + "metadata",
            new XElement(Ns + "id", id),
            new XElement(Ns + "version", version),
            license is null ? null : new XElement(Ns + "license", new XAttribute("type", "expression"), license),
            new XElement(Ns + "dependencies", groups.Select(g => new XElement(Ns + "group",
                new XAttribute("targetFramework", g.Framework),
                g.Dependencies.Select(d => new XElement(Ns + "dependency", new XAttribute("id", d.Id), new XAttribute("version", d.Version)))))),
            frameworkReferences is null ? null : new XElement(Ns + "frameworkReferences",
                new XElement(Ns + "group", new XAttribute("targetFramework", libFrameworks[0]),
                    frameworkReferences.Select(r => new XElement(Ns + "frameworkReference", new XAttribute("name", r))))));

        var document = new XDocument(new XElement(Ns + "package", metadata));
        var entries = libFrameworks.Select(f => $"lib/{f}/{id}.dll").Append($"{id}.nuspec");

        return PackageInfo.Parse(document.ToString(), entries);
    }
}
