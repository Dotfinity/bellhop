using System.Reflection;

namespace Bellhop.Storage;

/// <summary>Reads the migration scripts the SQL stores embed in their assemblies.</summary>
internal static class EmbeddedResources
{
    /// <summary>
    /// The migration embedded in <paramref name="assembly"/> as <paramref name="resourceName"/>, with <c>\n</c> line
    /// endings whatever the checkout it was built from used, so the rendered scripts are the same on every OS.
    /// </summary>
    /// <exception cref="InvalidOperationException">The assembly embeds no such resource.</exception>
    public static string ReadMigration(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The embedded migration {resourceName} is missing from {assembly.FullName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
