using System.Xml.Linq;

namespace Bellhop.Packaging.Tests.Packages;

internal static class Nuspec
{
    private static readonly XNamespace _ns = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd";

    public static PackageInfo Package(
        string id = "Bellhop",
        string version = "0.1.0-preview.1",
        (string Framework, (string Id, string Version)[] Dependencies)[]? groups = null)
    {
        string[] frameworks = ["net10.0", "net11.0"];
        groups ??= frameworks.Select(f => (f, Array.Empty<(string, string)>())).ToArray();

        var metadata = new XElement(_ns + "metadata",
            new XElement(_ns + "id", id),
            new XElement(_ns + "version", version),
            new XElement(_ns + "dependencies", groups.Select(g => new XElement(_ns + "group",
                new XAttribute("targetFramework", g.Framework),
                g.Dependencies.Select(d => new XElement(_ns + "dependency", new XAttribute("id", d.Id), new XAttribute("version", d.Version)))))));

        var document = new XDocument(new XElement(_ns + "package", metadata));
        var entries = frameworks.Select(f => $"lib/{f}/{id}.dll").Append($"{id}.nuspec");

        return PackageInfo.Parse(document.ToString(), entries);
    }
}
